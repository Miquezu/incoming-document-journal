using System.Diagnostics;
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
    private static readonly SemaphoreSlim recognition = new(1);
    // Only the worker holding recognition may initialize or use the process-wide engine.
    private static RapidOcr? engine;

    internal static async Task<PdfImportResult> ReadFirstPageAsync(string path, Func<byte[], Task<byte[]>>? render = null) =>
        (await RecognizeFile(path, render, Stopwatch.GetTimestamp())).Result;

    internal static async Task<(PdfSuggestions Suggestions, FileStream Input)> ReadAutomaticAsync(
        string path, TimeSpan timeout, Func<byte[], Task<byte[]>>? render = null, bool needSender = true, bool needTitle = true)
    {
        var started = Stopwatch.GetTimestamp();
        var operation = RecognizeFile(path, render, started, timeout, needSender, needTitle);
        try
        {
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            var (result, input) = await operation.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            return (result.Suggestions, input!);
        }
        catch (TimeoutException)
        {
            // Only the worker can release its slot; close any source it returns after the editor has moved on.
            _ = operation.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Input?.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static Task<(PdfImportResult Result, FileStream? Input)> RecognizeFile(
        string path, Func<byte[], Task<byte[]>>? render, long started, TimeSpan? budget = null,
        bool needSender = true, bool needTitle = true) => Task.Run(async () =>
    {
        if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для подсказок выберите PDF.");
        if (!recognition.Wait(0)) throw new InvalidOperationException("Распознавание другого PDF ещё не завершилось. Повторите позже.");
        FileStream? input = null;
        try
        {
            TimeSpan Remaining() => budget is { } limit ? limit - Stopwatch.GetElapsedTime(started) : TimeSpan.MaxValue;
            CheckDeadline(Remaining());
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            var length = input.Length;
            if (length is <= 0 or > MaxBytes) throw new ArgumentException("Локальные подсказки поддерживают PDF размером до 50 МБ. Вложение можно добавить без распознавания.");
            CheckDeadline(Remaining());
            var bytes = new byte[(int)length];
            await input.ReadExactlyAsync(bytes);
            var result = await Recognize(bytes, render, budget.HasValue, Remaining, needSender, needTitle);
            CheckDeadline(Remaining());
            if (!budget.HasValue) return (result, (FileStream?)null);
            var recognizedSource = input;
            input = null;
            return (result, recognizedSource);
        }
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            throw new InvalidOperationException("PDF занят другой программой. Дождитесь окончания сканирования или закройте файл в другой программе, затем повторите.");
        }
        finally
        {
            try { input?.Dispose(); }
            finally { recognition.Release(); }
        }
    });

    private static void CheckDeadline(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
    }

    private static async Task<PdfImportResult> Recognize(byte[] bytes, Func<byte[], Task<byte[]>>? render, bool autoFill,
        Func<TimeSpan> remaining, bool needSender, bool needTitle)
    {
        var stage = "чтение структуры PDF";
        var advice = "Проверьте, открывается ли оригинал в просмотрщике PDF и не запрашивает ли пароль.";
        try
        {
            // Automatic fields must come from the visible page, not from text hidden by an overlay.
            if (!autoFill)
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
                    var result = Result(lines, "Текстовый слой первой страницы PDF", reliableCoordinates, autoFill: false);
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

            stage = "отрисовка первой страницы";
            CheckDeadline(remaining());
            var imageBytes = await (render ?? RenderFirstPageAsync)(bytes);
            CheckDeadline(remaining());
            stage = "подготовка изображения";
            var pageImage = autoFill ? null : PageImage(imageBytes);
            using var image = SKBitmap.Decode(imageBytes) ?? throw new InvalidDataException();
            stage = "загрузка компонентов OCR";
            advice = "Проверьте, что установлен Microsoft Visual C++ 2022 x64 и в папке приложения есть Ocr\\rapid.";
            CheckDeadline(remaining());
            var ocr = engine ??= LoadModels();
            stage = "распознавание текста";
            advice = "Попробуйте другой PDF. Если ошибка повторяется, сообщите код ошибки.";
            CheckDeadline(remaining());
            const string source = "Локальный RapidOCR первой страницы (PP-OCRv5 Cyrillic)";
            var titleVetoed = false;
            if (autoFill && image.Height >= 3)
            {
                using var crop = new SKBitmap();
                var cropHeight = (int)Math.Ceiling(image.Height * .68);
                if (cropHeight < image.Height && image.ExtractSubset(crop, new(0, 0, image.Width, cropHeight)))
                {
                    var started = Stopwatch.GetTimestamp();
                    var completeThrough = (double)cropHeight / image.Height - .012;
                    var lines = Detect(ocr, crop, image.Height, 1600).Where(line => line.Top + line.Height < completeThrough);
                    var upper = Result(lines, source, allowTextRequisites: false, autoFill: true, completeThrough, needTitle ? image : null);
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    titleVetoed = upper.Suggestions.TitleHasUnreadLine;
                    // shortcut: a full pass is uninterruptible; only risk a retry with no usable result and a conservative reserve.
                    if (!NeedsFullPass(upper.Suggestions, needSender, needTitle) || remaining() < FullPassReserve(elapsed))
                        return upper;
                }
            }

            CheckDeadline(remaining());
            var ocrLines = Detect(ocr, image, image.Height, autoFill ? 1600 : 2000).ToArray();
            var reliableOcrCoordinates = pageImage is null || pageImage.PixelWidth == image.Width && pageImage.PixelHeight == image.Height &&
                ocrLines.All(PdfTextSelection.HasBounds);
            var recognizedPage = Result(ocrLines, source, false, autoFill, visiblePage: autoFill && needTitle && !titleVetoed ? image : null);
            // A second pass may miss the evidence that ruled out the title.
            if (titleVetoed)
                recognizedPage = recognizedPage with { Suggestions = recognizedPage.Suggestions with { Title = null, TitleHasUnreadLine = true } };
            return pageImage is null ? recognizedPage : WithPreview(recognizedPage, pageImage, reliableOcrCoordinates);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or TimeoutException))
        {
            // Parser errors may contain document text: never expose them in the UI or logs.
            throw new InvalidOperationException($"Не удалось прочитать первую страницу PDF: {stage} (0x{ex.GetBaseException().HResult:X8}). " +
                $"{advice} Уже добавленные вложения не изменены. Реквизиты можно заполнить вручную.");
        }
    }

    internal static TimeSpan FullPassReserve(TimeSpan upperPass) =>
        TimeSpan.FromSeconds(Math.Max(6, upperPass.TotalSeconds * 2));

    internal static bool NeedsFullPass(PdfSuggestions upper, bool needSender, bool needTitle) =>
        (needSender || needTitle && !upper.TitleHasUnreadLine) &&
        !(needSender && upper.Sender is not null || needTitle && upper.Title is not null);

    internal static bool HasInkBetween(SKBitmap page, PdfTextLine above, PdfTextLine below)
    {
        var left = (int)Math.Ceiling(Math.Min(above.Left, below.Left) * page.Width);
        var right = (int)Math.Floor(Math.Min(above.Left + above.Width, below.Left + below.Width) * page.Width);
        var top = (int)Math.Ceiling((above.Top + above.Height) * page.Height) + 1;
        var bottom = (int)Math.Floor(below.Top * page.Height) - 1;
        if (right - left < 24) return false;
        // shortcut: detect a band of visible dark ink only; pale, skewed or overlapping rows may need manual review.
        var minRows = Math.Max(4, (int)Math.Ceiling(page.Height * .0015));
        var overlap = right - (int)Math.Ceiling(Math.Max(above.Left, below.Left) * page.Width);
        var minDark = Math.Max(6, (int)Math.Ceiling(overlap * .12));
        for (int y = top, streak = 0; y < bottom; y++)
        {
            var dark = 0;
            var runs = 0;
            var gap = 2;
            for (int x = left; x < right && (dark < minDark || runs < 3); x++)
            {
                var pixel = page.GetPixel(x, y);
                if (pixel.Alpha >= 128 && pixel.Red < 128 && pixel.Green < 128 && pixel.Blue < 128)
                {
                    if (gap >= 2) runs++;
                    gap = 0;
                    dark++;
                }
                else gap++;
            }
            streak = dark >= minDark && runs >= 3 ? streak + 1 : 0;
            if (streak >= minRows) return true;
        }
        return false;
    }

    private static RapidOcr LoadModels()
    {
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = RapidOcr.GetDefaultSessionOptions(numThread: 2);
        var candidate = new RapidOcr();
        try
        {
            var models = Path.Combine(AppContext.BaseDirectory, "Ocr", "rapid");
            candidate.InitModels(Path.Combine(models, "det.onnx"), Path.Combine(models, "cls.onnx"),
                Path.Combine(models, "rec.onnx"), Path.Combine(models, "keys.txt"), options);
            return candidate;
        }
        catch { candidate.Dispose(); throw; }
    }

    private static IEnumerable<PdfTextLine> Detect(RapidOcr ocr, SKBitmap raster, int pageHeight, int resize)
    {
        var recognized = ocr.Detect(raster, RapidOcrOptions.Default with { ImgResize = resize });
        foreach (var line in recognized.TextBlocks)
        {
            var confidence = line.CharScores is { Length: > 0 } scores ? scores.Average() : 0;
            if (line.BoxPoints.Count() != 4)
            {
                yield return new(line.Text, 0, 0, 0, confidence);
                continue;
            }
            // Upper crop starts at (0, 0); all positions stay in the full visible page's coordinate space.
            var points = line.BoxPoints.Select(p => new Point((double)p.X / raster.Width, (double)p.Y / pageHeight)).ToArray();
            var bounds = new Rect(new Point(points.Min(p => p.X), points.Min(p => p.Y)), new Point(points.Max(p => p.X), points.Max(p => p.Y)));
            yield return new PdfTextLine(line.Text, bounds.Left, bounds.Top, bounds.Height, confidence, bounds.Width) { Outline = points };
        }
    }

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

    private static PdfImportResult Result(IEnumerable<PdfTextLine> input, string source, bool allowTextRequisites, bool autoFill,
        double completeThrough = 1, SKBitmap? visiblePage = null)
    {
        var lines = input.OrderBy(l => l.Top).ThenBy(l => l.Left).Take(1000).ToArray();
        var text = string.Join(Environment.NewLine, lines.Select(l => l.Text.Trim()));
        if (text.Length > 30_000) text = text[..30_000];
        return new(text, source, PdfSuggestionParser.Suggest(lines, allowTextRequisites, autoFill, completeThrough,
                visiblePage is null ? null : (above, below) => HasInkBetween(visiblePage, above, below)),
            "Это подсказки, а не проверенные реквизиты. Сверьте их с оригиналом; ненужные поля очистите. Отправитель может оказаться адресатом; тему программа не пересказывает. " + RequisiteNotice) { Lines = lines };
    }
}
