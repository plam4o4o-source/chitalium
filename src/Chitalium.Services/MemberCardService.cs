using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Chitalium.Core;
using Chitalium.Data;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Services;

/// <summary>Настройки на електронната членска карта.</summary>
public static class MemberCardKeys
{
    // На този компютър (не се връщат от резервно копие – виж BackupService.LocalSettingPrefixes):
    // копие от неизвестен източник не може да пренасочи данните на членовете към друг сървър.
    public const string Enabled = "memberscard.enabled";
    public const string Url = "memberscard.url";
    public const string UploadKey = "memberscard.key";
    public const string LastSync = "memberscard.lastSync";
    public const string LastHash = "memberscard.lastHash";
    public const string LastCount = "memberscard.lastCount";
    public const string LastError = "memberscard.lastError";
    public const string LastAttempt = "memberscard.lastAttempt";
    /// <summary>Кои членове (Id) и проверяващи са на сървъра след последното изпращане – JSON списък, напр. ["12","v3f…"].</summary>
    public const string Sent = "memberscard.sent";

    // Данни на читалището (пренасят се с копието).
    public const string Activation = "members.card.activation";
    public const string Iban = "members.card.iban";
    public const string Holder = "members.card.holder";
    public const string Bank = "members.card.bank";
    public const string Reason = "members.card.reason";
    /// <summary>Проверяващи (служители с код за проверка на QR) – JSON списък; кодът се пази само като SHA-256.</summary>
    public const string Verifiers = "members.card.verifiers";

    public const string DefaultUrl = "https://chyavorec.org/api/members";
}

public sealed record MemberCardSettings(bool Enabled, string Url, string UploadKey, string Activation, string Iban, string Holder, string Bank, string Reason);

/// <param name="PendingRemovals">Колко отписани, оттеглили съгласие членове и премахнати проверяващи още са на сървъра.</param>
public sealed record MemberCardStatus(MemberCardActivation Activation, bool Enabled, bool Configured, DateTime? LastSync, int? LastCount, string? LastError,
    bool HasServerData, int PendingRemovals);

public sealed record MemberAccessInfo(bool HasConsent, DateTime? ConsentOn, string? RecordedBy, string? Guardian, bool HasPin, DateTime? PinIssuedOn);

/// <summary>Служител, който проверява QR кодовете на членовете (вход в приложението с код).</summary>
public sealed record MemberCardVerifier(string Id, string Name, string CodeHash, DateTime CreatedOn);

public enum MemberCardSyncOutcome { NotConfigured, Unchanged, Sent, Failed }

public sealed record MemberCardSyncResult(MemberCardSyncOutcome Outcome, int Members, string? Message);

/// <summary>
/// Електронна членска карта: съгласие и ПИН на членовете и изпращане на снимка на регистъра към моста
/// (chyavorec.org/api/members). Изпращат се само членовете със записано съгласие и издаден ПИН, които не са
/// отписани – номер, име, вид, дата на приемане, хеш на ПИН и платени години. Адрес, телефон, имейл и бележки – никога.
/// Отписан член или оттеглено съгласие = членът липсва в следващата снимка и достъпът му спира. Това изтриване стига до
/// сървъра и когато автоматичното изпращане е изключено (виж <see cref="SyncAsync"/>).
/// </summary>
public class MemberCardService(IDbFactory dbFactory, ICurrentUser currentUser, AuditService audit, IClock clock, SettingsService settings,
    ISecretProtector protector, LicenseOptions license, HttpClient http)
    : ServiceBase(dbFactory, currentUser, audit)
{
    /// <summary>Неизменена снимка се изпраща пак след толкова време (мостът вижда, че програмата работи).</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromHours(12);
    /// <summary>Колко години назад се изпращат плащанията: картата показва текущата и четири предишни години.</summary>
    public const int PaidYears = 5;
    private readonly SemaphoreSlim _sync = new(1, 1);

    // ------------------------------------------------------------------ активация и настройки

    public async Task<MemberCardActivation> ActivationAsync()
    {
        var code = await settings.GetAsync(MemberCardKeys.Activation);
        return string.IsNullOrWhiteSpace(code)
            ? MemberCardActivation.Invalid("Не е въведен код за активация.")
            : MemberCardCrypto.VerifyActivation(code, license.PublicKey, DateOnly.FromDateTime(clock.Today));
    }

    /// <summary>Модулът е активиран (валиден код) – само тогава се показва онлайн достъпът в „Членове“.</summary>
    public async Task<bool> IsActivatedAsync() => (await ActivationAsync()).IsValid;

    public async Task<MemberCardSettings> LoadSettingsAsync()
    {
        var key = await settings.GetAsync(MemberCardKeys.UploadKey);
        return new MemberCardSettings(
            await settings.GetBoolAsync(MemberCardKeys.Enabled, false),
            await settings.GetAsync(MemberCardKeys.Url, MemberCardKeys.DefaultUrl),
            key is { Length: > 0 } ? protector.Unprotect(key) ?? "" : "",
            await settings.GetAsync(MemberCardKeys.Activation, ""),
            await settings.GetAsync(MemberCardKeys.Iban, ""),
            await settings.GetAsync(MemberCardKeys.Holder, ""),
            await settings.GetAsync(MemberCardKeys.Bank, ""),
            await settings.GetAsync(MemberCardKeys.Reason, ""));
    }

    public async Task SaveSettingsAsync(MemberCardSettings s)
    {
        RequireAdmin();
        var url = s.Url.Trim().TrimEnd('/');
        if (url.Length == 0) url = MemberCardKeys.DefaultUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ValidationException("Адресът на моста трябва да започва с https://");
        var activation = s.Activation.Trim();
        if (activation.Length > 0)
        {
            var check = MemberCardCrypto.VerifyActivation(activation, license.PublicKey, DateOnly.FromDateTime(clock.Today));
            if (check.Org is null) throw new ValidationException(check.Problem ?? "Невалиден код за активация.");
        }
        var iban = NormalizeIban(s.Iban);
        if (iban.Length > 0 && !IsValidIban(iban)) throw new ValidationException("IBAN-ът не е валиден – проверете цифрите.");
        var key = s.UploadKey.Trim();
        if (LooksLikeHash(key))
            throw new ValidationException("Това прилича на хеша (SHA-256) на ключа, а не на самия ключ. " +
                                          "В CHITALIUM се поставя ключът; хешът отива на сървъра (keySha256).");
        if (s.Enabled && (activation.Length == 0 || key.Length == 0))
            throw new ValidationException("За да включите синхронизацията, въведете кода за активация и ключа за качване.");

        var before = await LoadSettingsAsync();
        await settings.SetAsync(MemberCardKeys.Enabled, s.Enabled);
        await settings.SetAsync(MemberCardKeys.Url, url);
        await settings.SetAsync(MemberCardKeys.UploadKey, key.Length > 0 ? protector.Protect(key) : "");
        await settings.SetAsync(MemberCardKeys.Activation, activation);
        await settings.SetAsync(MemberCardKeys.Iban, iban);
        await settings.SetAsync(MemberCardKeys.Holder, s.Holder.Trim());
        await settings.SetAsync(MemberCardKeys.Bank, s.Bank.Trim());
        await settings.SetAsync(MemberCardKeys.Reason, s.Reason.Trim());
        // Нов адрес или ключ – следващата синхронизация изпраща всичко наново.
        if (before.Url != url || before.UploadKey != key) await settings.SetAsync(MemberCardKeys.LastHash, "");
        await Audit.LogAsync("Променени настройки на електронната членска карта", "Settings", null,
            s.Enabled ? "синхронизацията е включена" : "синхронизацията е изключена");
    }

    public async Task<MemberCardStatus> StatusAsync()
    {
        var s = await LoadSettingsAsync();
        var last = await settings.GetAsync(MemberCardKeys.LastSync);
        int? count = int.TryParse(await settings.GetAsync(MemberCardKeys.LastCount), out var c) ? c : null;
        await using var db = DbFactory.Create();
        return new MemberCardStatus(await ActivationAsync(), s.Enabled, s.UploadKey.Length > 0 && s.Activation.Length > 0,
            DateTime.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : null,
            count,
            await settings.GetAsync(MemberCardKeys.LastError) is { Length: > 0 } e ? e : null,
            count > 0 || await ReadSentAsync(settings) is { Count: > 0 },
            await PendingRemovalsAsync(db, settings));
    }

    /// <summary>Какво е на сървъра; null – изпращано е от версия преди 2.6.0, която не го записва.</summary>
    private static async Task<HashSet<string>?> ReadSentAsync(SettingsService settings)
    {
        var json = await settings.GetAsync(MemberCardKeys.Sent);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<HashSet<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Колко отписани или оттеглили съгласие членове и премахнати проверяващи още са на сървъра (няма връзка, изтекъл код
    /// за активация, изключено изпращане).
    /// </summary>
    internal static async Task<int> PendingRemovalsAsync(ChitaliumDbContext db, SettingsService settings)
    {
        if (await ReadSentAsync(settings) is not { Count: > 0 } sent) return 0;
        var current = (await db.MemberAccess.AsNoTracking().Where(a => a.PinHash != null && a.PinHash != "" && a.Member!.LeftOn == null)
            .Select(a => a.MemberId).ToListAsync()).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        current.UnionWith(ParseVerifiers(await settings.GetAsync(MemberCardKeys.Verifiers)).Select(v => v.Id));
        return sent.Count(id => !current.Contains(id));
    }

    public async Task<int> PendingRemovalsAsync()
    {
        await using var db = DbFactory.Create();
        return await PendingRemovalsAsync(db, settings);
    }

    public static string NormalizeIban(string? iban) => new string((iban ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    /// <summary>Проверка по ISO 13616 (mod 97).</summary>
    public static bool IsValidIban(string iban)
    {
        iban = NormalizeIban(iban);
        if (iban.Length is < 15 or > 34 || !char.IsAsciiLetter(iban[0]) || !char.IsAsciiLetter(iban[1])) return false;
        var rearranged = iban[4..] + iban[..4];
        var rem = 0;
        foreach (var ch in rearranged)
        {
            if (char.IsAsciiDigit(ch)) rem = (rem * 10 + (ch - '0')) % 97;
            else if (char.IsAsciiLetterUpper(ch)) rem = (rem * 100 + (ch - 'A' + 10)) % 97;
            else return false;
        }
        return rem == 1;
    }

    // ------------------------------------------------------------------ проверяващи

    public const int MaxVerifiers = 50;

    public async Task<IReadOnlyList<MemberCardVerifier>> ListVerifiersAsync() => ParseVerifiers(await settings.GetAsync(MemberCardKeys.Verifiers));

    private static IReadOnlyList<MemberCardVerifier> ParseVerifiers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<MemberCardVerifier>>(json) ?? [])
                .Where(v => v is { Id.Length: > 0, Name.Length: > 0 } && v.CodeHash is { Length: 64 })
                .OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Добавя проверяващ и връща кода му – единственият път, когато кодът се вижда.</summary>
    public async Task<(MemberCardVerifier Verifier, string Code)> AddVerifierAsync(string name)
    {
        RequireAdmin();
        await RequireActivatedAsync();
        name = (name ?? "").Trim();
        if (name.Length == 0) throw new ValidationException("Въведете име на проверяващия.");
        if (name.Length > 80) throw new ValidationException("Името е твърде дълго (до 80 знака).");
        var list = (await ListVerifiersAsync()).ToList();
        if (list.Count >= MaxVerifiers) throw new ValidationException($"Допускат се до {MaxVerifiers} проверяващи.");
        if (list.Any(v => string.Equals(v.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            throw new ValidationException("Вече има проверяващ с това име. За нов код първо премахнете стария.");
        var code = MemberCardCrypto.NewVerifierCode();
        var v = new MemberCardVerifier("v" + Guid.NewGuid().ToString("N")[..12], name, MemberCardCrypto.HashVerifierCode(code), clock.Now);
        list.Add(v);
        await settings.SetAsync(MemberCardKeys.Verifiers, JsonSerializer.Serialize(list));
        await Audit.LogAsync("Добавен проверяващ за електронната членска карта", "Settings", null, name);
        return (v, code);
    }

    /// <summary>Премахва проверяващ – след следващата синхронизация кодът му спира да важи и за вече влезлите устройства.</summary>
    public async Task RemoveVerifierAsync(string id)
    {
        RequireAdmin();
        var list = (await ListVerifiersAsync()).ToList();
        var v = list.FirstOrDefault(x => x.Id == id);
        if (v is null) return;
        list.Remove(v);
        await settings.SetAsync(MemberCardKeys.Verifiers, JsonSerializer.Serialize(list));
        await Audit.LogAsync("Премахнат проверяващ за електронната членска карта", "Settings", null, v.Name);
    }

    // ------------------------------------------------------------------ съгласие и ПИН

    public async Task<MemberAccessInfo> GetAccessAsync(int memberId)
    {
        await using var db = DbFactory.Create();
        var a = await db.MemberAccess.AsNoTracking().FirstOrDefaultAsync(x => x.MemberId == memberId);
        return a is null
            ? new MemberAccessInfo(false, null, null, null, false, null)
            : new MemberAccessInfo(true, a.ConsentOn, a.ConsentRecordedBy, a.GuardianName, a.PinHash is { Length: > 0 }, a.PinIssuedOn);
    }

    /// <summary>Записва писменото съгласие на члена (или на родител/настойник за член под 14 г.).</summary>
    public async Task RecordConsentAsync(int memberId, DateTime consentOn, string? guardianName)
    {
        RequireEdit();
        await RequireActivatedAsync();
        if (consentOn.Date > clock.Today) throw new ValidationException("Датата на съгласието е в бъдещето.");
        await using var db = DbFactory.Create();
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId) ?? throw new ValidationException("Членът не е намерен.");
        if (m.LeftOn is not null) throw new ValidationException("Членът е отписан – онлайн достъп не се дава.");
        var a = await db.MemberAccess.FirstOrDefaultAsync(x => x.MemberId == memberId);
        var isNew = a is null;
        a ??= new MemberOnlineAccess { MemberId = memberId, CreatedAt = clock.Now };
        a.ConsentOn = consentOn.Date;
        a.ConsentRecordedBy = CurrentUser.User?.FullName is { Length: > 0 } full ? full : CurrentUser.Name;
        a.GuardianName = string.IsNullOrWhiteSpace(guardianName) ? null : guardianName.Trim();
        a.UpdatedAt = clock.Now;
        if (isNew) db.MemberAccess.Add(a);
        await db.SaveChangesAsync();
        await Audit.LogAsync("Записано съгласие за електронна членска карта", "Member", memberId,
            $"№ {m.Number} {m.FullName}, {a.ConsentOn:dd.MM.yyyy}" + (a.GuardianName is { } g ? $", от {g}" : ""));
    }

    /// <summary>Записът в журнала за оттеглено съгласие; по него възстановяването от копие не връща съгласието.</summary>
    internal const string WithdrawnAction = "Оттеглено съгласие за електронна членска карта";

    /// <summary>Оттегляне на съгласието: съгласието и ПИН хешът се изтриват; при следващата синхронизация членът изчезва от моста.</summary>
    public async Task WithdrawConsentAsync(int memberId)
    {
        // Правото на члена не зависи от лиценза: оттеглянето работи и когато редактирането е спряно.
        if (CurrentUser.Role < UserRole.Clerk) throw new AccessDeniedException("Нямате права за тази операция.");
        await using var db = DbFactory.Create();
        var a = await db.MemberAccess.Include(x => x.Member).FirstOrDefaultAsync(x => x.MemberId == memberId);
        if (a is null) return;
        db.MemberAccess.Remove(a);
        await db.SaveChangesAsync();
        await Audit.LogAsync(WithdrawnAction, "Member", memberId, $"№ {a.Member?.Number} {a.Member?.FullName}");
    }

    /// <summary>Издава нов ПИН (6 цифри) и връща него – единственият път, когато ПИН-ът се вижда. Старият спира да важи.</summary>
    public async Task<string> IssuePinAsync(int memberId)
    {
        RequireEdit();
        await RequireActivatedAsync();
        await using var db = DbFactory.Create();
        var a = await db.MemberAccess.Include(x => x.Member).FirstOrDefaultAsync(x => x.MemberId == memberId)
                ?? throw new ValidationException("Първо запишете съгласието на члена.");
        if (a.Member?.LeftOn is not null) throw new ValidationException("Членът е отписан – ПИН не се издава.");
        var pin = MemberCardCrypto.NewPin();
        a.PinHash = await Task.Run(() => MemberCardCrypto.HashPin(pin));
        a.PinIssuedOn = clock.Now;
        a.UpdatedAt = clock.Now;
        await db.SaveChangesAsync();
        await Audit.LogAsync("Издаден ПИН за електронна членска карта", "Member", memberId, $"№ {a.Member?.Number} {a.Member?.FullName}");
        return pin;
    }

    private async Task RequireActivatedAsync()
    {
        var act = await ActivationAsync();
        if (!act.IsValid) throw new ValidationException("Електронната членска карта не е активирана: " + act.Problem);
    }

    // ------------------------------------------------------------------ снимка и синхронизация

    private static string KindCode(MemberKind k) => k switch
    {
        MemberKind.Supporting => "supporting",
        MemberKind.Collective => "collective",
        _ => "regular",
    };

    /// <summary>Тялото за моста (JSON) и броят на членовете в него. <paramref name="empty"/> – без членове (изтриване от сървъра).</summary>
    public async Task<(string Json, string Hash, int Count)> BuildSnapshotAsync(bool empty = false)
    {
        var s = await BuildAsync(empty, _ => true);
        return (s.Json, s.Hash, s.Count);
    }

    private sealed record Snapshot(string Json, string Hash, int Count, IReadOnlyList<string> Ids);

    /// <param name="include">Кои от членовете и проверяващите да влязат (по Id) – за изпращане само на изтриванията.</param>
    private async Task<Snapshot> BuildAsync(bool empty, Func<string, bool> include)
    {
        static string Key(int memberId) => memberId.ToString(CultureInfo.InvariantCulture);
        await using var db = DbFactory.Create();
        var members = empty
            ? []
            : await db.MemberAccess.AsNoTracking()
                .Where(a => a.PinHash != null && a.PinHash != "" && a.Member!.LeftOn == null)
                .Select(a => new { a.Member!.Id, a.Member.Number, a.Member.FullName, a.Member.JoinedOn, a.Member.Kind, a.PinHash })
                .OrderBy(x => x.Number)
                .ToListAsync();
        members = members.Where(m => include(Key(m.Id))).ToList();
        var verifiers = (empty ? [] : await ListVerifiersAsync()).Where(v => include(v.Id)).Take(MaxVerifiers).ToList();
        var ids = members.Select(m => m.Id).ToList();
        var fromYear = clock.Today.Year - PaidYears;
        var payments = (await db.Dues.AsNoTracking().Where(d => ids.Contains(d.MemberId) && d.Year >= fromYear).ToListAsync())
            .GroupBy(d => d.MemberId).ToDictionary(g => g.Key, g => g.OrderBy(d => d.Year).ToList());

        decimal.TryParse(await settings.GetAsync(SettingKeys.DuesAmount), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount);
        var body = new
        {
            v = 1,
            generated = (string?)null,
            activation = await settings.GetAsync(MemberCardKeys.Activation, ""),
            dues = new
            {
                amount = Math.Max(0, amount),
                iban = await settings.GetAsync(MemberCardKeys.Iban, ""),
                holder = await settings.GetAsync(MemberCardKeys.Holder, ""),
                bank = await settings.GetAsync(MemberCardKeys.Bank, ""),
                reason = await settings.GetAsync(MemberCardKeys.Reason, ""),
            },
            verifiers = verifiers.Select(v => new { id = v.Id, name = v.Name, code = v.CodeHash }).ToList(),
            members = members.Select(m => new
            {
                no = m.Number,
                name = m.FullName.Length > 160 ? m.FullName[..160] : m.FullName,
                since = m.JoinedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                kind = KindCode(m.Kind),
                pin = m.PinHash,
                paid = (payments.GetValueOrDefault(m.Id) ?? []).TakeLast(200).Select(p => new
                {
                    year = p.Year,
                    amount = p.Amount,
                    paidOn = p.PaidOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                }).ToList(),
            }).ToList(),
        };
        // Отпечатъкът е без „generated“ – неизменен регистър не се изпраща наново на всеки 15 минути.
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(body)));
        var json = JsonSerializer.Serialize(body with { generated = clock.Now.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) });
        return new Snapshot(json, hash, members.Count, [.. members.Select(m => Key(m.Id)), .. verifiers.Select(v => v.Id)]);
    }

    /// <summary>
    /// Изпраща снимката към моста, ако синхронизацията е включена и нещо е променено (или е минало <see cref="ResendAfter"/>).
    /// Не хвърля при мрежова грешка – резултатът и последната грешка се пазят за „Настройки“.
    /// При изключено изпращане на сървъра стигат само изтриванията: оттегленото съгласие не бива да зависи от тази отметка.
    /// </summary>
    public async Task<MemberCardSyncResult> SyncAsync(bool force = false, CancellationToken ct = default)
    {
        var s = await LoadSettingsAsync();
        var removalsOnly = !s.Enabled;
        if (removalsOnly && !await NeedsRemovalAsync()) return new(MemberCardSyncOutcome.NotConfigured, 0, null);
        if (s.UploadKey.Length == 0 || s.Activation.Length == 0)
            return await PendingRemovalsAsync() > 0
                ? await FailAsync("Липсва ключът за качване или кодът за активация.")
                : new(MemberCardSyncOutcome.NotConfigured, 0, null);
        return await SendAsync(s, empty: false, force, ct, removalsOnly);
    }

    /// <summary>
    /// Има ли на сървъра нещо за изтриване. Когато изпращането е изключено още от версия преди 2.6.0, не е записано кой е
    /// изпратен – тогава сървърът се изчиства веднъж до членовете, които и сега имат съгласие.
    /// </summary>
    private async Task<bool> NeedsRemovalAsync() =>
        await PendingRemovalsAsync() > 0
        || await ReadSentAsync(settings) is null && int.TryParse(await settings.GetAsync(MemberCardKeys.LastCount), out var n) && n > 0;

    /// <summary>Членовете и проверяващите, които вече са на сървъра – само те остават там при изключено изпращане.</summary>
    private async Task<Func<string, bool>> AlreadySentAsync()
    {
        if (await ReadSentAsync(settings) is { } sent) return sent.Contains;
        // Преди 2.6.0: на сървъра са тези, чийто ПИН и код са издадени преди последното изпращане.
        var last = DateTime.TryParse(await settings.GetAsync(MemberCardKeys.LastSync), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.MinValue;
        await using var db = DbFactory.Create();
        var known = (await db.MemberAccess.AsNoTracking().Where(a => a.PinIssuedOn != null && a.PinIssuedOn <= last).Select(a => a.MemberId).ToListAsync())
            .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        known.UnionWith((await ListVerifiersAsync()).Where(v => v.CreatedOn <= last).Select(v => v.Id));
        return known.Contains;
    }

    /// <summary>Изтрива членовете от моста (изпраща празна снимка) и изключва синхронизацията.</summary>
    public async Task<MemberCardSyncResult> DisableAndClearAsync(CancellationToken ct = default)
    {
        RequireAdmin();
        var s = await LoadSettingsAsync();
        MemberCardSyncResult result = new(MemberCardSyncOutcome.NotConfigured, 0, null);
        if (s.UploadKey.Length > 0 && s.Activation.Length > 0)
        {
            result = await SendAsync(s, empty: true, force: true, ct);
            if (result.Outcome == MemberCardSyncOutcome.Failed) return result;
        }
        else if ((await StatusAsync()).HasServerData)
        {
            return await FailAsync("Липсва ключът за качване или кодът за активация – без тях данните на сървъра не могат да бъдат изтрити.");
        }
        await settings.SetAsync(MemberCardKeys.Enabled, false);
        await settings.SetAsync(MemberCardKeys.LastHash, "");
        await Audit.LogAsync("Изключена електронна членска карта", "Settings", null,
            result.Outcome == MemberCardSyncOutcome.Sent ? "данните на членовете са изтрити от сървъра" : "без изпращане");
        return result;
    }

    private async Task<MemberCardSyncResult> SendAsync(MemberCardSettings s, bool empty, bool force, CancellationToken ct, bool removalsOnly = false)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var act = MemberCardCrypto.VerifyActivation(s.Activation, license.PublicKey, DateOnly.FromDateTime(clock.Today));
            if (act.Org is null) return await FailAsync(act.Problem ?? "Невалиден код за активация.");
            var (json, hash, count, ids) = await BuildAsync(empty, removalsOnly ? await AlreadySentAsync() : _ => true);
            var lastHash = await settings.GetAsync(MemberCardKeys.LastHash);
            var lastSync = await settings.GetAsync(MemberCardKeys.LastSync);
            var recent = DateTime.TryParse(lastSync, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last) && clock.Now - last < ResendAfter;
            if (!force && !empty && hash == lastHash && recent) return new(MemberCardSyncOutcome.Unchanged, count, null);

            await settings.SetAsync(MemberCardKeys.LastAttempt, clock.Now);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{s.Url.TrimEnd('/')}/{Uri.EscapeDataString(act.Org)}/sync")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.UploadKey);
            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return await FailAsync("Няма връзка със сървъра на членската карта (" + ex.Message + ").");
            }
            using (resp)
            {
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var msg = ServerMessage(text) ?? resp.ReasonPhrase ?? "";
                    // При изтекъл код за активация сървърът отказва новите данни, но изтрива оттеглените и го потвърждава (по-стар сървър – не).
                    if (RemovalsApplied(text) && await ReadSentAsync(settings) is { } before)
                        await settings.SetAsync(MemberCardKeys.Sent, JsonSerializer.Serialize(before.Intersect(ids)));
                    return await FailAsync((int)resp.StatusCode switch
                    {
                        401 => "Сървърът не приема ключа за качване. Проверете го в „Настройки“.",
                        403 => "Сървърът отказа кода за активация: " + msg,
                        404 => "Сървърът не познава тази организация (404). Проверете адреса и кода за активация.",
                        503 => "Сървърът на членската карта още не е настроен (503).",
                        var c => $"Сървърът върна грешка {c}: {msg}",
                    });
                }
            }
            await settings.SetAsync(MemberCardKeys.LastHash, empty ? "" : hash);
            await settings.SetAsync(MemberCardKeys.LastSync, clock.Now);
            await settings.SetAsync(MemberCardKeys.LastCount, count);
            await settings.SetAsync(MemberCardKeys.Sent, JsonSerializer.Serialize(ids));
            await settings.SetAsync(MemberCardKeys.LastError, "");
            return new(MemberCardSyncOutcome.Sent, count, null);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>64 шестнадесетични знака – SHA-256 в hex, т.е. хешът, поставен по погрешка вместо ключа.</summary>
    internal static bool LooksLikeHash(string key) =>
        key.Length == 64 && key.All(Uri.IsHexDigit);

    private async Task<MemberCardSyncResult> FailAsync(string message)
    {
        await settings.SetAsync(MemberCardKeys.LastError, message);
        return new(MemberCardSyncOutcome.Failed, 0, message);
    }

    private static bool RemovalsApplied(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("removalsApplied", out var r) && r.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ServerMessage(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
