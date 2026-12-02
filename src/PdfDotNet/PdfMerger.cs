namespace pdfdotnet;

using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Writer;
using ReaderDocument = UglyToad.PdfPig.PdfDocument;

/// <summary>Combines the pages of existing PDF documents in input order.</summary>
public static class PdfMerger
{
    private static readonly string[] UnsupportedCatalogKeys =
    [
        "AcroForm", "Outlines", "Names", "Dests", "StructTreeRoot", "OCProperties",
        "Collection", "OpenAction", "AA", "Perms", "AF", "PageLabels"
    ];

    /// <summary>
    /// Merges PDFs into a new document. Document metadata and signatures are not preserved.
    /// PDFs with unsupported interactive or structural features are rejected.
    /// </summary>
    /// <param name="documents">Complete PDF files, ordered as their pages should appear.</param>
    /// <returns>The merged PDF bytes.</returns>
    public static byte[] Merge(IReadOnlyList<byte[]> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count == 0)
            throw new ArgumentException("At least one PDF is required.", nameof(documents));

        using var builder = new PdfDocumentBuilder();
        var sources = new List<ReaderDocument>();
        try
        {
            for (var index = 0; index < documents.Count; index++)
            {
                var bytes = documents[index] ?? throw new ArgumentException(
                    $"PDF at index {index} is null.", nameof(documents));
                try
                {
                    var source = ReaderDocument.Open(bytes, ParsingOptions.LenientParsingOff);
                    sources.Add(source);
                    ValidateSource(source);
                    for (var page = 1; page <= source.NumberOfPages; page++)
                        builder.AddPage(source, page);
                }
                catch (PdfDocumentFormatException exception)
                {
                    throw new PdfMergeException(index, "The input is not a supported PDF.", exception);
                }
                catch (PdfDocumentEncryptedException exception)
                {
                    throw new PdfMergeException(index, "Encrypted PDFs are not supported.", exception);
                }
                catch (NotSupportedException exception)
                {
                    throw new PdfMergeException(index, exception.Message, exception);
                }
                catch (ArgumentOutOfRangeException exception)
                {
                    throw new PdfMergeException(index, "The PDF content could not be parsed.", exception);
                }
            }

            return builder.Build();
        }
        finally
        {
            foreach (var source in sources)
                source.Dispose();
        }
    }

    private static void ValidateSource(ReaderDocument source)
    {
        if (source.IsEncrypted)
            throw new NotSupportedException("Encrypted PDFs are not supported.");
        if (source.NumberOfPages == 0)
            throw new NotSupportedException("PDFs without pages are not supported.");

        var catalog = source.Structure.Catalog.CatalogDictionary;
        foreach (var key in UnsupportedCatalogKeys)
        {
            if (catalog.TryGet(NameToken.Create(key), out _))
                throw new NotSupportedException($"PDF catalog feature /{key} cannot be preserved.");
        }

        if (!catalog.TryGet(NameToken.Create("Pages"), out var root))
            throw new PdfDocumentFormatException("The catalog has no page tree.");

        var visited = new HashSet<IndirectReference>();
        ValidatePageTree(source, root, false, visited, 0);
    }

    private static void ValidatePageTree(ReaderDocument source, IToken nodeToken, bool hasInheritedResources,
        HashSet<IndirectReference> visited, int depth)
    {
        if (depth > 256)
            throw new PdfDocumentFormatException("Page tree nesting exceeds the supported depth.");

        if (nodeToken is IndirectReferenceToken reference && !visited.Add(reference.Data))
            throw new PdfDocumentFormatException("The page tree contains a repeated node.");

        var node = Resolve(source, nodeToken) as DictionaryToken
            ?? throw new PdfDocumentFormatException("A page tree node is not a dictionary.");
        var hasResources = node.TryGet(NameToken.Create("Resources"), out _);
        if (hasResources && hasInheritedResources)
            throw new NotSupportedException("Multiple inherited page resource dictionaries cannot be copied safely.");

        if (node.TryGet(NameToken.Create("Kids"), out var kidsToken))
        {
            var kids = Resolve(source, kidsToken) as ArrayToken
                ?? throw new PdfDocumentFormatException("Page tree Kids must be an array.");
            foreach (var child in kids.Data)
                ValidatePageTree(source, child, hasInheritedResources || hasResources, visited, depth + 1);
            return;
        }

        foreach (var key in new[] { "Annots", "AA", "PresSteps", "B" })
        {
            if (node.TryGet(NameToken.Create(key), out _))
                throw new NotSupportedException($"Page feature /{key} cannot be copied safely.");
        }

        if (node.TryGet(NameToken.Create("Contents"), out var contents))
        {
            var resolved = Resolve(source, contents);
            if (resolved is ArrayToken array)
            {
                foreach (var item in array.Data)
                {
                    if (item is not IndirectReferenceToken || Resolve(source, item) is not StreamToken)
                        throw new NotSupportedException("Page content arrays must contain indirect streams.");
                }
            }
            else if (resolved is StreamToken)
            {
                if (contents is not IndirectReferenceToken)
                    throw new NotSupportedException("Direct page content streams are not supported.");
            }
            else if (resolved is not NullToken)
            {
                throw new PdfDocumentFormatException("Page contents must be a stream or array.");
            }
        }
    }

    private static IToken Resolve(ReaderDocument source, IToken token)
    {
        var seen = new HashSet<IndirectReference>();
        while (token is IndirectReferenceToken reference)
        {
            if (!seen.Add(reference.Data))
                throw new PdfDocumentFormatException("The PDF contains a circular indirect reference.");
            token = source.Structure.TokenScanner.Get(reference.Data)?.Data
                ?? throw new PdfDocumentFormatException("The PDF contains an unresolved indirect reference.");
        }

        return token;
    }
}

/// <summary>Identifies an input that could not be merged.</summary>
public sealed class PdfMergeException : Exception
{
    /// <summary>The zero-based index of the input document.</summary>
    public int InputIndex { get; }

    internal PdfMergeException(int inputIndex, string message, Exception innerException)
        : base($"PDF at index {inputIndex}: {message}", innerException)
    {
        InputIndex = inputIndex;
    }
}
