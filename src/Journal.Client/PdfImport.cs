using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using Windows.Storage.Streams;

namespace Journal.Client;

internal static class PdfImport
{
    internal const long MaxBytes = 50 * 1024 * 1024;
    private const string RequisiteNotice = "Дата и номер предлагаются только из однозначной строки текстового PDF без крупного растрового изображения. Для сканов выберите строку или введите значения вручную: OCR не позволяет надёжно отличить печатное от рукописного.";

    internal static Task<PdfImportResult> ReadFirstPageAsync(string path, Func<byte[], Task<byte[]>>? render = null) => Task.Run(async () =>
    {
        if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для подсказок выберите PDF.");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > MaxBytes) throw new ArgumentException("Локальные подсказки поддерживают PDF размером до 50 МБ. Вложение можно добавить без распознавания.");
        using var buffer = new MemoryStream((int)input.Length);
        await input.CopyToAsync(buffer);
        var bytes = buffer.ToArray();
        try
        {
            using (var pdf = PdfDocument.Open(bytes))
            {
                if (pdf.NumberOfPages < 1) throw new InvalidDataException();
                var page = pdf.GetPage(1);
                if (page.Letters.Count > 100_000) throw new InvalidDataException();
                if (page.Width <= 0 || page.Height <= 0 || !double.IsFinite(page.Width + page.Height)) throw new InvalidDataException();
                var textLines = DocstrumBoundingBoxes.Instance.GetBlocks(page.GetWords(NearestNeighbourWordExtractor.Instance))
                    .SelectMany(b => b.TextLines).ToArray();
                var lines = textLines.Select(l => new PdfTextLine(l.Text, l.BoundingBox.Left / page.Width,
                    1 - l.BoundingBox.Top / page.Height, l.BoundingBox.Height / page.Height, Width: l.BoundingBox.Width / page.Width)).ToArray();
                var largeRaster = page.GetImages().Sum(i => Math.Abs(i.BoundingBox.Width * i.BoundingBox.Height)) > page.Width * page.Height * .5;
                if (!largeRaster && lines.Any(l => l.Text.Any(char.IsLetterOrDigit)) && !lines.Any(l => l.Text.Contains('\uFFFD')))
                {
                    // shortcut: unverified PdfPig transforms disable selection/requisites; support them only with renderer-alignment tests.
                    var reliableCoordinates = page.Rotation.Value == 0 && page.MediaBox.Bounds.Left == 0 && page.MediaBox.Bounds.Bottom == 0 &&
                        page.CropBox.Bounds.Equals(page.MediaBox.Bounds) && textLines.All(l => Math.Abs(l.BoundingBox.Rotation) < .01) &&
                        page.Letters.All(l => l.TextOrientation == UglyToad.PdfPig.Content.TextOrientation.Horizontal);
                    var result = Result(lines, "Текстовый слой первой страницы PDF", reliableCoordinates);
                    try
                    {
                        var preview = PageImage(await (render ?? RenderFirstPageAsync)(bytes));
                        reliableCoordinates &= Math.Abs((double)preview.PixelWidth / preview.PixelHeight / (page.Width / page.Height) - 1) < .005;
                        return WithPreview(result, preview, reliableCoordinates);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return result with { PreviewNotice = "Не удалось показать страницу. Выделение недоступно; текстовые подсказки сохранены. Сверьте PDF во внешнем просмотрщике и введите или исправьте поля вручную." };
                    }
                }
            }

            var imageBytes = await (render ?? RenderFirstPageAsync)(bytes);
            var pageImage = PageImage(imageBytes);
            using var image = SKBitmap.Decode(imageBytes) ?? throw new InvalidDataException();
            var models = Path.Combine(AppContext.BaseDirectory, "Ocr", "rapid");
            OrtEnv.Instance().DisableTelemetryEvents();
            using var options = RapidOcr.GetDefaultSessionOptions(numThread: 2);
            using var engine = new RapidOcr();
            engine.InitModels(Path.Combine(models, "det.onnx"), Path.Combine(models, "cls.onnx"),
                Path.Combine(models, "rec.onnx"), Path.Combine(models, "keys.txt"), options);
            var recognized = engine.Detect(image, RapidOcrOptions.Default with { ImgResize = 2000 });
            var ocrLines = new List<PdfTextLine>();
            // OCR coordinates belong to this raster, independently of the PDF's CropBox/Rotate.
            var reliableOcrCoordinates = pageImage.PixelWidth == image.Width && pageImage.PixelHeight == image.Height;
            foreach (var line in recognized.TextBlocks)
            {
                var confidence = line.CharScores is { Length: > 0 } scores ? scores.Average() : 0;
                var block = new PdfTextLine(line.Text, 0, 0, 0, confidence);
                if (line.BoxPoints.Count() == 4)
                {
                    var points = line.BoxPoints.Select(p => new Point((double)p.X / image.Width, (double)p.Y / image.Height)).ToArray();
                    var bounds = new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)), new Point(points.Max(p => p.X), points.Max(p => p.Y)));
                    block = new(line.Text, bounds.Left, bounds.Top, bounds.Height, confidence, bounds.Width) { Outline = points };
                }
                reliableOcrCoordinates &= PdfTextSelection.HasBounds(block);
                ocrLines.Add(block);
            }
            return WithPreview(Result(ocrLines, "Локальный RapidOCR первой страницы (PP-OCRv5 Cyrillic)", false), pageImage, reliableOcrCoordinates);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Parser errors may contain document text: never expose them in the UI or logs.
            throw new InvalidOperationException("Не удалось локально прочитать первую страницу PDF. Возможно, файл защищён/повреждён либо отсутствуют компоненты OCR (включая Visual C++ 2022 x64). Вложение не удалено; заполните реквизиты вручную.");
        }
    });

    internal static async Task<byte[]> RenderFirstPageAsync(byte[] bytes)
    {
        using var sourceBytes = new MemoryStream(bytes);
        using var source = sourceBytes.AsRandomAccessStream();
        var document = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(source);
        using var first = document.GetPage(0);
        if (first.Size.Width <= 0 || first.Size.Height <= 0 || !double.IsFinite(first.Size.Width + first.Size.Height)) throw new InvalidDataException();
        var scale = Math.Min(3000 / Math.Max(first.Size.Width, first.Size.Height), 300.0 / 96);
        using var imageStream = new InMemoryRandomAccessStream();
        await first.RenderToStreamAsync(imageStream, new Windows.Data.Pdf.PdfPageRenderOptions
        {
            DestinationWidth = Math.Max(1, (uint)(first.Size.Width * scale)),
            DestinationHeight = Math.Max(1, (uint)(first.Size.Height * scale))
        });
        imageStream.Seek(0);
        using var imageBytes = new MemoryStream();
        await imageStream.AsStreamForRead().CopyToAsync(imageBytes);
        var rendered = imageBytes.ToArray();
        using var bitmap = SKBitmap.Decode(rendered) ?? throw new InvalidDataException();
        var longest = Math.Max(bitmap.Width, bitmap.Height);
        if (longest <= 3000) return rendered;
        // Windows can exceed the requested pixel dimensions at non-100% display DPI.
        using var resized = bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(bitmap.Width * 3000.0 / longest)),
            Math.Max(1, (int)(bitmap.Height * 3000.0 / longest))), new SKSamplingOptions(SKFilterMode.Linear)) ?? throw new InvalidDataException();
        using var encoded = resized.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException();
        return encoded.ToArray();
    }

    private static BitmapSource PageImage(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream; image.EndInit();
        image.Freeze();
        return image;
    }

    private static PdfImportResult WithPreview(PdfImportResult result, BitmapSource image, bool reliable) => result with
    {
        PageImage = image,
        CanSelectText = reliable && result.Lines.Any(PdfTextSelection.HasBounds),
        PreviewNotice = reliable ? "" : "Выделение отключено: координаты строк нельзя надёжно сопоставить с изображением. Сверьте страницу и заполните поля вручную."
    };

    private static PdfImportResult Result(IEnumerable<PdfTextLine> input, string source, bool allowTextRequisites)
    {
        var lines = input.OrderBy(l => l.Top).ThenBy(l => l.Left).Take(1000).ToArray();
        var text = string.Join(Environment.NewLine, lines.Select(l => l.Text.Trim()));
        if (text.Length > 30_000) text = text[..30_000];
        return new(text, source, PdfSuggestionParser.Suggest(lines, allowTextRequisites),
            "Это подсказки, а не проверенные реквизиты. Сверьте их с оригиналом; ненужные поля очистите. Отправитель может оказаться адресатом; тему программа не пересказывает. " + RequisiteNotice) { Lines = lines };
    }
}
