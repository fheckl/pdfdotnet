using System.Text;
using pdfdotnet;
using ReaderDocument = UglyToad.PdfPig.PdfDocument;

namespace PdfDotNet.Tests;

public class PdfFormTests
{
    [Test]
    public async Task DrawForm_ImportsTextResourcesAndReusesForm()
    {
        using var source = new PdfDocument();
        source.AddPage(PdfPaperSize.A4).DrawText("Vector text", 30, 50, PdfFont.Helvetica, 12);
        using var sourceStream = new MemoryStream();
        source.Save(sourceStream);

        var sourceBytes = sourceStream.ToArray();
        var form = PdfForm.FromBytes(sourceBytes);
        Array.Clear(sourceBytes);
        using var target = new PdfDocument();
        var page = target.AddPage(PdfPaperSize.A4);
        page.DrawForm(form, 10, 20, form.Width, form.Height);
        page.DrawForm(form, 20, 30, form.Width, form.Height);
        target.AddPage(PdfPaperSize.A4).DrawForm(form, 10, 20, form.Width, form.Height);
        using var output = new MemoryStream();
        target.Save(output);

        using var reader = ReaderDocument.Open(output.ToArray());
        await Assert.That(reader.GetPage(1).Text).Contains("Vector text");
        await Assert.That(reader.GetPage(2).Text).Contains("Vector text");
        var pdf = Encoding.Latin1.GetString(output.ToArray());
        await Assert.That(pdf.Split("/Subtype /Form").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task DrawForm_PreservesNestedFormsAndResetsInheritedColor()
    {
        using var source = new PdfDocument();
        source.AddPage(PdfPaperSize.A4).DrawText("Nested", 30, 50, PdfFont.Helvetica, 12);
        using var first = new MemoryStream();
        source.Save(first);

        using var intermediate = new PdfDocument();
        intermediate.AddPage(PdfPaperSize.A4).DrawForm(PdfForm.FromBytes(first.ToArray()), 0, 0,
            PdfPaperSize.A4.WidthPoints, PdfPaperSize.A4.HeightPoints);
        using var second = new MemoryStream();
        intermediate.Save(second);
        var nestedForm = PdfForm.FromBytes(second.ToArray());

        using var target = new PdfDocument();
        var page = target.AddPage(PdfPaperSize.A4);
        page.DrawText("Red", 10, 10, PdfFont.Helvetica, 10, 1, 0, 0);
        page.DrawForm(nestedForm, 0, 0, nestedForm.Width, nestedForm.Height);
        using var output = new MemoryStream();
        target.Save(output);

        using var reader = ReaderDocument.Open(output.ToArray());
        var letters = reader.GetPage(1).Letters;
        var nested = letters.First(letter => letter.Value == "N");
        var (red, green, blue) = nested.FillColor.ToRGBValues();
        await Assert.That(red).IsEqualTo(0);
        await Assert.That(green).IsEqualTo(0);
        await Assert.That(blue).IsEqualTo(0);
    }

    [Test]
    public async Task DrawForm_RespectsCropOriginAndTopLeftCoordinates()
    {
        var form = PdfForm.FromBytes(CreatePage("/CropBox [10 20 60 120]", "10 20 50 100 re f\n"));
        using var document = new PdfDocument();
        document.Options.CoordinateSystem = PdfCoordinateSystem.TopLeft;
        var page = document.AddPage(PdfPaperSize.Custom("test", 200, 200));
        page.DrawForm(form, 30, 40, 100, 50);
        using var output = new MemoryStream();
        document.Save(output);

        await Assert.That(form.Width).IsEqualTo(50);
        await Assert.That(form.Height).IsEqualTo(100);
        var pdf = Encoding.Latin1.GetString(output.ToArray());
        await Assert.That(pdf).Contains("2 0 0 0.5 10 100 cm /Fm1 Do Q");
        using var reader = ReaderDocument.Open(output.ToArray());
        await Assert.That(reader.NumberOfPages).IsEqualTo(1);
    }

    [Test]
    public void FromBytes_RejectsUnsupportedPageFeatures()
    {
        Assert.Throws<NotSupportedException>(() => PdfForm.FromBytes(CreatePage("/Rotate 90", "")));
        Assert.Throws<NotSupportedException>(() => PdfForm.FromBytes(CreatePage("/Annots []", "")));
        Assert.Throws<NotSupportedException>(() => PdfForm.FromBytes(CreatePage("/UserUnit 2", "")));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfForm.FromBytes(CreatePage("", ""), 2));
    }

    private static byte[] CreatePage(string pageExtras, string content)
    {
        using var output = new MemoryStream();
        var writer = new PdfObjectWriter(output);
        writer.WriteHeader();
        for (var i = 0; i < 4; i++) writer.NextObjectNumber();
        writer.BeginObject(1);
        writer.WriteRaw("<< /Type /Catalog /Pages 2 0 R >>\n");
        writer.EndObject();
        writer.BeginObject(2);
        writer.WriteRaw("<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << >> >>\n");
        writer.EndObject();
        writer.BeginObject(3);
        writer.WriteRaw($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R {pageExtras} >>\n");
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
}
