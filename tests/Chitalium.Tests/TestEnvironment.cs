using Chitalium.Core;
using Chitalium.Data;
using Chitalium.Reports;
using Chitalium.Services;
using Chitalium.Updater;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chitalium.Tests;

public sealed class FakeClock : IClock
{
    public DateTime Now { get; set; } = new(2026, 12, 12, 10, 0, 0);
    public DateTime Today => Now.Date;
}

/// <summary>Фалшив HTTP отговор за моста на членската карта; пази последната заявка.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
        _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return Respond(request);
    }
}

public sealed class PlainProtector : ISecretProtector
{
    public string Protect(string plain) => "enc:" + plain;
    public string? Unprotect(string protectedText) => protectedText.StartsWith("enc:") ? protectedText[4..] : null;
}

/// <summary>Изолирана среда за един тест: собствена папка с данни, реална SQLite база и реалните услуги.</summary>
public sealed class TestEnvironment : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "chitalium-tests", Guid.NewGuid().ToString("N"));
    public ServiceProvider Services { get; }
    public FakeClock Clock { get; } = new();
    public CurrentUser CurrentUser { get; } = new();
    public FakeUpdateBackend Backend { get; } = new();
    public FakeHttpHandler Http { get; } = new();
    /// <summary>Тестов „лицензен“ ключ – с него се подписват кодовете за активация на членската карта.</summary>
    public static readonly System.Security.Cryptography.ECDsa CardKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

    public TestEnvironment(bool initialize = true, string appVersion = "1.0.0")
    {
        var paths = new AppPaths(Root);
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton<IAppPaths>(paths);
        sc.AddSingleton<IClock>(Clock);
        sc.AddSingleton<ICurrentUser>(CurrentUser);
        sc.AddSingleton(new AppInfo(appVersion));
        sc.AddSingleton<IDbFactory>(new DbFactory(paths.DatabaseFile));
        sc.AddSingleton<ISecretProtector, PlainProtector>();
        sc.AddSingleton<IUpdateBackend>(Backend);
        sc.AddSingleton(new HttpClient(Http));
        sc.AddSingleton(new LicenseOptions(Convert.ToBase64String(CardKey.ExportSubjectPublicKeyInfo())));
        sc.AddSingleton<IOcrEngine>(SharedOcr.Instance);
        sc.AddSingleton<ITextExtractor, TextExtractor>();
        foreach (var t in new[]
                 {
                     typeof(AuditService), typeof(UserService), typeof(AccessControlService), typeof(SettingsService), typeof(DocumentService), typeof(AttachmentService),
                     typeof(ContactService), typeof(InventoryService), typeof(CashService), typeof(ProjectService), typeof(DonationService), typeof(HallService), typeof(VolunteerService), typeof(NsiReportService), typeof(MemberService), typeof(MeetingService), typeof(ActivityService), typeof(ReceiptService), typeof(TaskService), typeof(ReminderService), typeof(CaseFileService),
                     typeof(DashboardService), typeof(BackupService), typeof(BackupMirrorService), typeof(DatabaseInitializer), typeof(DemoDataService), typeof(UpdateManager),
                     typeof(ReportService), typeof(DocumentGenerator), typeof(LetterheadService), typeof(CustomTemplateService), typeof(EmailImportService), typeof(EmailSender), typeof(DocumentStamper), typeof(ExternalDocumentService), typeof(ChitalishteDocuments), typeof(MemberCardService)
                 })
            sc.AddSingleton(t);
        Services = sc.BuildServiceProvider();
        Backend.Current = SemVersion.Parse(appVersion);

        if (initialize)
        {
            Get<DatabaseInitializer>().InitializeAsync().GetAwaiter().GetResult();
            LoginAs(UserRole.Administrator);
        }
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    public IAppPaths Paths => Get<IAppPaths>();

    public void LoginAs(UserRole role) =>
        CurrentUser.User = new User { Id = 1, UserName = role == UserRole.Administrator ? "admin" : "user", FullName = "Тест", Role = role };

    public Document NewDoc(DocumentDirection direction, string subject = "Покана за общо събрание", string correspondent = "Община Яворец", DateTime? date = null) =>
        new() { Direction = direction, Subject = subject, Correspondent = correspondent, RegDate = date ?? Clock.Today };

    public string CreateFile(string name, string content)
    {
        var dir = Path.Combine(Root, "input");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, content);
        return file;
    }

    public void Dispose()
    {
        Services.Dispose();
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Заместител на Velopack за тестовете на логиката по обновяване.</summary>
public sealed class FakeUpdateBackend : IUpdateBackend
{
    public bool IsInstalled { get; set; } = true;
    public SemVersion Current { get; set; } = new(1, 0, 0);
    public SemVersion CurrentVersion => Current;
    public Dictionary<UpdateChannel, string?> Published { get; } = new();
    public Queue<Exception> CheckFailures { get; } = new();
    public Queue<Exception> DownloadFailures { get; } = new();
    public Exception? VerifyFailure { get; set; }
    public Exception? ApplyFailure { get; set; }
    public int CheckCalls { get; private set; }
    public int DownloadCalls { get; private set; }
    public IProgress<int>? LastProgress { get; private set; }
    public ReleaseInfo? Applied { get; private set; }
    public UpdateSettings? LastSettings { get; private set; }

    public Task<ReleaseInfo?> GetLatestAsync(UpdateSettings settings, UpdateChannel channel, CancellationToken ct)
    {
        CheckCalls++;
        LastSettings = settings;
        if (CheckFailures.Count > 0) throw CheckFailures.Dequeue();
        return Task.FromResult(Published.GetValueOrDefault(channel) is { } v
            ? new ReleaseInfo(SemVersion.Parse(v), channel) { PublishedAt = new DateTime(2026, 12, 1), Notes = "Промени", Size = 5_000_000, CanInstall = IsInstalled }
            : null);
    }

    public Task DownloadAsync(UpdateSettings settings, ReleaseInfo release, IProgress<int> progress, CancellationToken ct)
    {
        DownloadCalls++;
        LastProgress = progress;
        if (DownloadFailures.Count > 0) throw DownloadFailures.Dequeue();
        progress.Report(50);
        progress.Report(100);
        return Task.CompletedTask;
    }

    public Task VerifyAsync(UpdateSettings settings, ReleaseInfo release, CancellationToken ct) =>
        VerifyFailure is null ? Task.CompletedTask : Task.FromException(VerifyFailure);

    public void ApplyOnExitAndRestart(UpdateSettings settings, ReleaseInfo release)
    {
        if (ApplyFailure is not null) throw ApplyFailure;
        Applied = release;
    }
}

/// <summary>Един OCR за всички тестове (зареждането на модела отнема около секунда).</summary>
public static class SharedOcr
{
    public static readonly TesseractOcr Instance = new(Microsoft.Extensions.Logging.Abstractions.NullLogger<TesseractOcr>.Instance);
}
