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
    private TesseractEngine? _engine;
    private bool _initialized;
    private string? _problem;

    public TesseractOcr(ILogger<TesseractOcr> log) : this(log, Path.Combine(AppContext.BaseDirectory, "tessdata")) { }

    public TesseractOcr(ILogger<TesseractOcr> log, string dataDir)
    {
        _log = log;
        _dataDir = dataDir;
    }

    public bool IsAvailable
    {
        get
        {
            lock (_gate) return Engine() is not null;
        }
    }

    public string? Problem
    {
        get
        {
            lock (_gate)
            {
                Engine();
                return _problem;
            }
        }
    }

    public string Recognize(byte[] image)
    {
        lock (_gate)
        {
            var engine = Engine() ?? throw new InvalidOperationException(_problem);
            if (IsTiff(image))
            {
                // Многостраничен TIFF (обичаен при факс и някои скенери) – всички страници.
                var temp = Path.Combine(Path.GetTempPath(), $"chitalium-ocr-{Guid.NewGuid():N}.tif");
                try
                {
                    File.WriteAllBytes(temp, image);
                    using var pages = PixArray.LoadMultiPageTiffFromFile(temp);
                    var parts = new List<string>();
                    foreach (var pix in pages) parts.Add(Run(engine, pix));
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

    private TesseractEngine? Engine()
    {
        if (_initialized) return _engine;
        _initialized = true;
        try
        {
            if (!File.Exists(Path.Combine(_dataDir, Language + ".traineddata")))
            {
                _problem = "Липсва езиковият модел за български (tessdata/bul.traineddata). Преинсталирайте програмата.";
                return null;
            }
            _engine = new TesseractEngine(_dataDir, Language, EngineMode.LstmOnly);
            _log.LogInformation("OCR (Tesseract {Version}) е готов", _engine.Version);
        }
        catch (Exception ex)
        {
            // Най-честата причина е липсващ Visual C++ Runtime или повреден файл на библиотеката.
            _problem = "Библиотеките за разпознаване на текст не могат да се заредят. Ако проблемът остане след рестартиране, " +
                       "инсталирайте „Microsoft Visual C++ Redistributable (x64)“ от сайта на Microsoft.";
            _log.LogWarning(ex, "OCR не е наличен");
            _engine = null;
        }
        return _engine;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _engine?.Dispose();
            _engine = null;
        }
    }
}
