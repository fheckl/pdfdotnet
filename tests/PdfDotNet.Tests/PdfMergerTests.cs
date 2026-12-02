using System.Globalization;
using System.Text;
using pdfdotnet;
using ReaderDocument = UglyToad.PdfPig.PdfDocument;

namespace PdfDotNet.Tests;

public class PdfMergerTests
{
    [Test]
    public async Task Merge_PreservesPageOrderTextAndSizes()
    {
        var first = CreatePdf(("First", PdfPaperSize.A4), ("Second", PdfPaperSize.Letter));
        var second = CreatePdf(("Third", PdfPaperSize.A5));

        var merged = PdfMerger.Merge([first, second]);
        using var document = ReaderDocument.Open(merged);

        await Assert.That(document.NumberOfPages).IsEqualTo(3);
        await Assert.That(document.GetPage(1).Text).Contains("First");
        await Assert.That(document.GetPage(2).Text).Contains("Second");
        await Assert.That(document.GetPage(3).Text).Contains("Third");
        await Assert.That(document.GetPage(1).Width).IsCloseTo(PdfPaperSize.A4.WidthPoints, 0.1);
        await Assert.That(document.GetPage(2).Width).IsCloseTo(PdfPaperSize.Letter.WidthPoints, 0.1);
        await Assert.That(document.GetPage(3).Width).IsCloseTo(PdfPaperSize.A5.WidthPoints, 0.1);
    }

    [Test]
    public async Task Merge_RejectsAnnotationsInsteadOfDroppingThem()
    {
        using var document = new PdfDocument();
        var page = document.AddPage(PdfPaperSize.A4);
        page.AddUriLink(10, 10, 40, 20, "https://example.com");
        using var stream = new MemoryStream();
        document.Save(stream);

        var exception = Assert.Throws<PdfMergeException>(
            () => PdfMerger.Merge([CreatePdf(("First", PdfPaperSize.A4)), stream.ToArray()]));

        await Assert.That(exception!.InputIndex).IsEqualTo(1);
        await Assert.That(exception.Message).Contains("/Annots");
    }

    [Test]
    public void Merge_RejectsNoDocumentsAndMalformedPdf()
    {
        Assert.Throws<ArgumentException>(() => PdfMerger.Merge([]));
        Assert.Throws<PdfMergeException>(() => PdfMerger.Merge([Encoding.ASCII.GetBytes("not a PDF")]));
    }

    [Test]
    public async Task Merge_PdfWithFractionalLineWidthUnderGermanCulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var commands = new PdfContentStream();
            commands.SetLineWidth(0.5);
            commands.EnsureLineWidth();
            await Assert.That(Encoding.UTF8.GetString(commands.ToBytes())).Contains("0.5 w\n");

            using var document = new PdfDocument();
            var page = document.AddPage(PdfPaperSize.A4);
            page.DrawLine(10, 10, 100, 100, 0.5);
            using var stream = new MemoryStream();
            document.Save(stream);

            var source = stream.ToArray();
            var merged = PdfMerger.Merge([source]);
            using var result = ReaderDocument.Open(merged);
            await Assert.That(result.NumberOfPages).IsEqualTo(1);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Test]
    public async Task Merge_PreservesInheritedResources()
    {
        var pdf = CreateMinimalPdf(
            "/Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >>",
            "", "BT /F1 12 Tf 10 20 Td (Inherited) Tj ET\n");

        using var result = ReaderDocument.Open(PdfMerger.Merge([pdf]));

        await Assert.That(result.GetPage(1).Text).Contains("Inherited");
    }

    [Test]
    public async Task Merge_RejectsConflictingInheritedResources()
    {
        var pdf = CreateMinimalPdf("/Resources << >>", "/Resources << >>");

        var exception = Assert.Throws<PdfMergeException>(() => PdfMerger.Merge([pdf]));

        await Assert.That(exception!.Message).Contains("resource dictionaries");
    }

    [Test]
    public async Task Merge_RejectsPageActions()
    {
        var pdf = CreateMinimalPdf("", "/AA << >>");

        var exception = Assert.Throws<PdfMergeException>(() => PdfMerger.Merge([pdf]));

        await Assert.That(exception!.Message).Contains("/AA");
    }

    [Test]
    public async Task Merge_ReportsIndexForInvalidContent()
    {
        var pdf = CreateMinimalPdf("", "", "0,5 w\n");

        var exception = Assert.Throws<PdfMergeException>(
            () => PdfMerger.Merge([CreatePdf(("First", PdfPaperSize.A4)), pdf]));

        await Assert.That(exception!.InputIndex).IsEqualTo(1);
    }

    private static byte[] CreateMinimalPdf(string parentExtras, string pageExtras, string content = "")
    {
        using var output = new MemoryStream();
        var writer = new PdfObjectWriter(output);
        writer.WriteHeader();
        for (var i = 0; i < 4; i++) writer.NextObjectNumber();
        writer.BeginObject(1);
        writer.WriteRaw("<< /Type /Catalog /Pages 2 0 R >>\n");
        writer.EndObject();
        writer.BeginObject(2);
        writer.WriteRaw($"<< /Type /Pages /Kids [3 0 R] /Count 1 {parentExtras} >>\n");
        writer.EndObject();
        writer.BeginObject(3);
        writer.WriteRaw($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R {pageExtras} >>\n");
        writer.EndObject();
        writer.BeginObject(4);
        var bytes = Encoding.ASCII.GetBytes(content);
        writer.WriteRaw($"<< /Length {bytes.Length} >>\n");
        writer.WriteStream(bytes);
        writer.EndObject();
        var offset = output.Position;
        writer.WriteXref(5);
        writer.WriteTrailer(5, 1, 0);
        writer.WriteStartXref(offset);
        return output.ToArray();
    }
    private static byte[] CreatePdf(params (string Text, PdfPaperSize Size)[] pages)
    {
        using var document = new PdfDocument();
        foreach (var (text, size) in pages)
            document.AddPage(size).DrawText(text, 50, 100, PdfFont.Helvetica, 12);
        using var stream = new MemoryStream();
        document.Save(stream);
        return stream.ToArray();
    }
}
