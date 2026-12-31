using Chitalium.Core;
using Microsoft.Extensions.Logging;
using Tesseract;

namespace Chitalium.Reports;

/// <summary>
/// Разпознаване на текст с Tesseract и модела за български език (tessdata_best/bul).
/// Работи без интернет. Нативните библиотеки изискват Microsoft Visual C++ Runtime, който се доставя с програмата.
/// Ако нещо липсва, OCR се изключва и търсенето продължава без него.
/// </summary>
public sealed class TesseractOcr : IOcrEngine, IDisposable
{
    public const string Language = "bul";

    private readonly ILogger<TesseractOcr> _log;
    private readonly string _dataDir;
    private readonly Lock _gate = new();
    // Отделно от ключалката на разпознаването: „работи ли OCR“ се пита от прозореца и не бива да чака края на страницата.
    private readonly Lazy<(TesseractEngine? Engine, string? Problem)> _init;
    private bool _disposed;

    public TesseractOcr(ILogger<TesseractOcr> log) : this(log, Path.Combine(AppContext.BaseDirectory, "tessdata")) { }

    public TesseractOcr(ILogger<TesseractOcr> log, string dataDir)
    {
        _log = log;
        _dataDir = dataDir;
        _init = new(Load);
    }

    public bool IsAvailable => _init.Value.Engine is not null;

    public string? Problem => _init.Value.Problem;

    public string Recognize(byte[] image, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var engine = _init.Value.Engine ?? throw new InvalidOperationException(_init.Value.Problem);
            if (IsTiff(image))
            {
                // Многостраничен TIFF (обичаен при факс и някои скенери) – всички страници.
                var temp = Path.Combine(Path.GetTempPath(), $"chitalium-ocr-{Guid.NewGuid():N}.tif");
                try
                {
                    File.WriteAllBytes(temp, image);
                    using var pages = PixArray.LoadMultiPageTiffFromFile(temp);
                    var parts = new List<string>();
                    foreach (var pix in pages)
                    {
                        ct.ThrowIfCancellationRequested();
                        parts.Add(Run(engine, pix));
                    }
                    return string.Join("\n", parts);
                }
                finally
                {
                    try { File.Delete(temp); } catch { /* временен файл */ }
                }
            }
            using var single = Pix.LoadFromMemory(image);
            return Run(engine, single);
        }
    }

    private static string Run(TesseractEngine engine, Pix pix)
    {
        using var page = engine.Process(pix, PageSegMode.Auto);
        return page.GetText() ?? "";
    }

    private static bool IsTiff(byte[] b) =>
        b.Length > 4 && ((b[0] == 'I' && b[1] == 'I' && b[2] == 42 && b[3] == 0) || (b[0] == 'M' && b[1] == 'M' && b[2] == 0 && b[3] == 42));

    private (TesseractEngine?, string?) Load()
    {
        try
        {
            if (!File.Exists(Path.Combine(_dataDir, Language + ".traineddata")))
                return (null, "Липсва езиковият модел за български (tessdata/bul.traineddata). Преинсталирайте програмата.");
            var engine = new TesseractEngine(_dataDir, Language, EngineMode.LstmOnly);
            _log.LogInformation("OCR (Tesseract {Version}) е готов", engine.Version);
            return (engine, null);
        }
        catch (Exception ex)
        {
            // Най-честата причина е липсващ Visual C++ Runtime или повреден файл на библиотеката.
            _log.LogWarning(ex, "OCR не е наличен");
            return (null, "Библиотеките за разпознаване на текст не могат да се заредят. Ако проблемът остане след рестартиране, " +
                          "инсталирайте „Microsoft Visual C++ Redistributable (x64)“ от сайта на Microsoft.");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_init.IsValueCreated) _init.Value.Engine?.Dispose();
        }
    }
}
