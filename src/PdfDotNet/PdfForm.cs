namespace pdfdotnet;

using System.Globalization;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Tokens;
using ReaderDocument = UglyToad.PdfPig.PdfDocument;

/// <summary>A reusable form containing the visible artwork of an existing PDF page.</summary>
public sealed class PdfForm
{
    private readonly DictionaryToken _resources;
    private readonly IToken? _group;
    private readonly byte[] _content;
    private readonly Dictionary<IndirectReference, IToken> _objects;

    private PdfForm(double left, double bottom, double width, double height, DictionaryToken resources,
        IToken? group, byte[] content, Dictionary<IndirectReference, IToken> objects)
    {
        Left = left;
        Bottom = bottom;
        Width = width;
        Height = height;
        _resources = resources;
        _group = group;
        _content = content;
        _objects = objects;
    }

    internal double Left { get; }
    internal double Bottom { get; }
    /// <summary>Width of the visible source page in points.</summary>
    public double Width { get; }
    /// <summary>Height of the visible source page in points.</summary>
    public double Height { get; }

    /// <summary>Imports a PDF page. Page numbers start at one.</summary>
    /// <remarks>Annotations and document-level features are not imported. Unsupported inputs are rejected.</remarks>
    public static PdfForm FromBytes(byte[] pdfBytes, int pageNumber = 1)
    {
        ArgumentNullException.ThrowIfNull(pdfBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageNumber);
        using var source = ReaderDocument.Open((byte[])pdfBytes.Clone(), ParsingOptions.LenientParsingOff);
        if (source.IsEncrypted)
            throw new NotSupportedException("Encrypted PDFs cannot be imported as forms.");
        if (source.Version > 1.7)
            throw new NotSupportedException("PDF versions newer than 1.7 cannot be imported as forms.");
        if (pageNumber > source.NumberOfPages)
            throw new ArgumentOutOfRangeException(nameof(pageNumber));

        var catalog = source.Structure.Catalog.CatalogDictionary;
        foreach (var key in new[] { "OCProperties", "AcroForm" })
            if (catalog.TryGet(NameToken.Create(key), out _))
                throw new NotSupportedException($"PDF catalog feature /{key} cannot be imported as a form.");

        var page = source.GetPage(pageNumber);
        if (page.Rotation.Value != 0)
            throw new NotSupportedException("Rotated PDF pages cannot yet be imported as forms.");
        foreach (var key in new[] { "Annots", "AA", "UserUnit" })
            if (page.Dictionary.TryGet(NameToken.Create(key), out _))
                throw new NotSupportedException($"PDF page feature /{key} cannot be imported as a form.");

        var bounds = page.CropBox.Bounds;
        if (!double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Bottom) ||
            !double.IsFinite(bounds.Right) || !double.IsFinite(bounds.Top) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
            bounds.Width <= 0 || bounds.Height <= 0)
            throw new PdfDocumentFormatException("The page crop box must have a positive finite size.");

        IToken? resources = null;
        var current = page.Dictionary;
        var parents = new HashSet<IndirectReference>();
        for (var depth = 0; ; depth++)
        {
            if (depth > 256)
                throw new PdfDocumentFormatException("Page tree nesting exceeds the supported depth.");
            if (current.TryGet(NameToken.Create("Resources"), out resources))
                break;
            if (!current.TryGet(NameToken.Create("Parent"), out var parent))
                break;
            if (parent is IndirectReferenceToken reference && !parents.Add(reference.Data))
                throw new PdfDocumentFormatException("The page tree contains a cycle.");
            current = Resolve(source, parent) as DictionaryToken
                ?? throw new PdfDocumentFormatException("A page parent is not a dictionary.");
        }

        var resourceDictionary = resources == null
            ? new DictionaryToken(new Dictionary<NameToken, IToken>())
            : Resolve(source, resources) as DictionaryToken
                ?? throw new PdfDocumentFormatException("Page resources are not a dictionary.");
        page.Dictionary.TryGet(NameToken.Create("Group"), out var group);
        if (group != null && Resolve(source, group) is not DictionaryToken)
            throw new PdfDocumentFormatException("The page group must be a dictionary.");

        using var content = new MemoryStream();
        if (page.Dictionary.TryGet(NameToken.Create("Contents"), out var contents))
        {
            var resolved = Resolve(source, contents);
            var streams = resolved is ArrayToken array ? array.Data : [resolved];
            foreach (var item in streams)
            {
                var stream = Resolve(source, item) as StreamToken
                    ?? throw new PdfDocumentFormatException("Page contents must contain streams.");
                var bytes = stream.Decode(source.Structure.FilterProvider);
                content.Write(bytes.Span);
                content.WriteByte((byte)'\n');
            }
        }

        var objects = new Dictionary<IndirectReference, IToken>();
        CollectReferences(source, resourceDictionary, objects, 0);
        if (group != null) CollectReferences(source, group, objects, 0);
        return new PdfForm(bounds.Left, bounds.Bottom, bounds.Width, bounds.Height, resourceDictionary,
            group, content.ToArray(), objects);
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

    private static void CollectReferences(ReaderDocument source, IToken token,
        Dictionary<IndirectReference, IToken> objects, int depth)
    {
        if (depth > 256)
            throw new NotSupportedException("The PDF resource graph is too deeply nested.");
        switch (token)
        {
            case IndirectReferenceToken reference:
                if (objects.ContainsKey(reference.Data)) return;
                var value = source.Structure.TokenScanner.Get(reference.Data)?.Data
                    ?? throw new PdfDocumentFormatException("The PDF contains an unresolved resource reference.");
                objects.Add(reference.Data, value);
                CollectReferences(source, value, objects, depth + 1);
                break;
            case DictionaryToken dictionary:
                if (dictionary.TryGet(NameToken.Create("OC"), out _))
                    throw new NotSupportedException("Optional content in form resources is not supported.");
                if (dictionary.TryGet(NameToken.Create("Type"), out var type))
                {
                    if (type.Equals(NameToken.Create("Page")) || type.Equals(NameToken.Create("Pages")) ||
                        type.Equals(NameToken.Create("Catalog")))
                        throw new NotSupportedException("Page or catalog references in form resources are not supported.");
                    if (type.Equals(NameToken.Create("OCG")) || type.Equals(NameToken.Create("OCMD")))
                        throw new NotSupportedException("Optional content in form resources is not supported.");
                }
                foreach (var item in dictionary.Data.Values)
                    CollectReferences(source, item, objects, depth + 1);
                break;
            case ArrayToken array:
                foreach (var item in array.Data)
                    CollectReferences(source, item, objects, depth + 1);
                break;
            case StreamToken stream:
                CollectReferences(source, stream.StreamDictionary, objects, depth + 1);
                break;
        }
    }

    internal void Write(PdfObjectWriter writer, int formObject)
    {
        var references = _objects.Keys.ToDictionary(key => key,
            _ => new IndirectReferenceToken(new IndirectReference(writer.NextObjectNumber(), 0)));
        foreach (var (reference, value) in _objects)
        {
            writer.BeginObject((int)references[reference].Data.ObjectNumber);
            writer.WriteToken(Remap(value, references));
            writer.EndObject();
        }

        writer.BeginObject(formObject);
        writer.WriteDictionaryStart();
        writer.WriteKey("/Type", "/XObject");
        writer.WriteKey("/Subtype", "/Form");
        writer.WriteKey("/FormType", "1");
        writer.WriteKey("/BBox", $"[{Number(Left)} {Number(Bottom)} {Number(Left + Width)} {Number(Bottom + Height)}]");
        writer.WriteRaw("/Resources ");
        writer.WriteToken(Remap(_resources, references));
        if (_group != null)
        {
            writer.WriteRaw("\n/Group ");
            writer.WriteToken(Remap(_group, references));
        }
        writer.WriteRaw("\n");
        writer.WriteKey("/Length", _content.Length.ToString(CultureInfo.InvariantCulture));
        writer.WriteDictionaryEnd();
        writer.WriteStream(_content);
        writer.EndObject();
    }

    private static IToken Remap(IToken token, Dictionary<IndirectReference, IndirectReferenceToken> references) =>
        token switch
        {
            IndirectReferenceToken reference => references[reference.Data],
            DictionaryToken dictionary => new DictionaryToken(dictionary.Data.ToDictionary(
                item => NameToken.Create(item.Key), item => Remap(item.Value, references))),
            ArrayToken array => new ArrayToken(array.Data.Select(item => Remap(item, references)).ToArray()),
            StreamToken stream => new StreamToken((DictionaryToken)Remap(stream.StreamDictionary, references), stream.Data),
            _ => token
        };

    private static string Number(double number) => number.ToString("0.##############################", CultureInfo.InvariantCulture);
}
