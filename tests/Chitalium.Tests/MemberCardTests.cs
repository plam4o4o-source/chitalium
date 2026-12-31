using System.Text;
using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
using Chitalium.Core;
using Chitalium.Services;

namespace Chitalium.Tests;

/// <summary>Електронна членска карта: съвместимост с моста, съгласие, ПИН, снимка и синхронизация.</summary>
public class MemberCardTests
{
    // Стойности, получени от Node (crypto на моста в chyavorec.org) – доказват съвместимостта на форматите.
    private const string NodePinHash = "pbkdf2-sha256$100000$AAECAwQFBgcICQoLDA0ODw==$Ql4/GuQzjK0Qa3tZMSDbiQB+Q+Wg492IQ+VrTPT2sa4=";
    private const string NodePublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEM7eaXV1pFuPTVHTejykwVGsukSu09iTIxip47/f6iKEp4Q4MaxTJUfNQPwbPr4IwJekPOQa/rLZjyR+LSqbBtA==";
    private const string NodeActivation = "eyJvcmciOiJ5YXZvcmVjIiwiZmVhdHVyZSI6Im1lbWJlcnMiLCJleHAiOiIyMDMwLTEyLTMxIn0.gAEa0zFHuxqNH_YUx61fmKkMrCZyFNcbUOVDy8RmNSO4eTUVieHEA-6F1XTyvFkI8ftnSNmwf3PE4NLMWIRaNw";

    private static string Activation(string org = "yavorec", int years = 1) =>
        MemberCardCrypto.CreateActivation(TestEnvironment.CardKey, org, new DateOnly(2026 + years, 12, 31));

    [Fact]
    public void Pin_HashFormat_CompatibleWithBridge()
    {
        Assert.True(MemberCardCrypto.VerifyPin("482915", NodePinHash));
        Assert.False(MemberCardCrypto.VerifyPin("482916", NodePinHash));
        var h = MemberCardCrypto.HashPin("482915", 100_000);
        Assert.Matches(@"^pbkdf2-sha256\$100000\$[A-Za-z0-9+/=]{24}\$[A-Za-z0-9+/=]{44}$", h);
        Assert.True(MemberCardCrypto.VerifyPin("482915", h));
        Assert.False(MemberCardCrypto.VerifyPin("482915", "plain"));
        Assert.Throws<ArgumentException>(() => MemberCardCrypto.HashPin("12345"));
    }

    [Fact]
    public void NewPin_IsSixDigits_NotTrivial()
    {
        for (var i = 0; i < 200; i++)
        {
            var pin = MemberCardCrypto.NewPin();
            Assert.Matches("^[0-9]{6}$", pin);
            Assert.False(MemberCardCrypto.IsWeakPin(pin));
        }
        Assert.True(MemberCardCrypto.IsWeakPin("111111"));
        Assert.True(MemberCardCrypto.IsWeakPin("123456"));
        Assert.True(MemberCardCrypto.IsWeakPin("987654"));
        Assert.True(MemberCardCrypto.IsWeakPin("121212"));
        Assert.False(MemberCardCrypto.IsWeakPin("482915"));
    }

    [Fact]
    public void Activation_NodeSigned_VerifiesInDotNet_AndChecks()
    {
        var today = new DateOnly(2026, 12, 18);
        var a = MemberCardCrypto.VerifyActivation(NodeActivation, NodePublicKey, today);
        Assert.True(a.IsValid);
        Assert.Equal("yavorec", a.Org);
        Assert.Equal(new DateOnly(2030, 12, 31), a.Expires);

        var pub = Convert.ToBase64String(TestEnvironment.CardKey.ExportSubjectPublicKeyInfo());
        Assert.False(MemberCardCrypto.VerifyActivation(NodeActivation, pub, today).IsValid);          // чужд ключ
        Assert.False(MemberCardCrypto.VerifyActivation(NodeActivation + "x", NodePublicKey, today).IsValid);
        Assert.False(MemberCardCrypto.VerifyActivation("", pub, today).IsValid);
        var expired = MemberCardCrypto.VerifyActivation(NodeActivation, NodePublicKey, new DateOnly(2031, 1, 1));
        Assert.False(expired.IsValid);
        Assert.Equal("yavorec", expired.Org);
        Assert.True(MemberCardCrypto.VerifyActivation(NodeActivation, NodePublicKey, new DateOnly(2030, 12, 31)).IsValid);
    }

    [Fact]
    public void Iban_Validation()
    {
        Assert.True(MemberCardService.IsValidIban("BG80 BNBG 9661 1020 3456 78"));
        Assert.False(MemberCardService.IsValidIban("BG81 BNBG 9661 1020 3456 78"));
        Assert.False(MemberCardService.IsValidIban("123"));
        Assert.Equal("BG80BNBG96611020345678", MemberCardService.NormalizeIban(" bg80 bnbg 9661 1020 3456 78 "));
    }

    private static async Task<(TestEnvironment Env, MemberCardService Cards, Member A, Member B)> SetupAsync(bool enable = true)
    {
        var env = new TestEnvironment();
        var cards = env.Get<MemberCardService>();
        var members = env.Get<MemberService>();
        await members.SetDefaultDuesAsync(10m);
        var a = await members.SaveAsync(new Member { FullName = "Мария Петрова", JoinedOn = new DateTime(2019, 2, 1), Address = "ул. Тайна 1", Phone = "0888123456", Email = "m@example.com", Notes = "лично" });
        var b = await members.SaveAsync(new Member { FullName = "Георги Колев", JoinedOn = new DateTime(2026, 1, 10), Kind = MemberKind.Supporting });
        await members.PayAsync(a.Id, 2025, 10m, new DateTime(2025, 3, 1), "К-1");
        await cards.SaveSettingsAsync(new MemberCardSettings(enable, "https://bridge.test/api/members/", "upload-key-1", Activation(),
            "BG80 BNBG 9661 1020 3456 78", "НЧ Яворец", "Банка", ""));
        return (env, cards, a, b);
    }

    [Fact]
    public async Task Deadlines_RemindAboutExpiringActivation()
    {
        Assert.Equal(new DateOnly(2030, 12, 31), MemberCardCrypto.ReadExpiry(NodeActivation));
        Assert.Null(MemberCardCrypto.ReadExpiry("боклук"));
        Assert.Null(MemberCardCrypto.ReadExpiry("e30.x"));   // {} – без дата

        var (env, _, _, _) = await SetupAsync();             // код до 31.12.2027
        using var disposeEnv = env;
        var reminders = env.Get<ReminderService>();
        Assert.DoesNotContain(await reminders.GetDeadlinesAsync(14), d => d.Kind == DeadlineKind.MemberCard);

        env.Clock.Now = new DateTime(2027, 11, 20, 10, 0, 0); // 41 дни преди изтичането – извън 14-дневния прозорец, но в 45-дневния
        var item = Assert.Single(await reminders.GetDeadlinesAsync(14), d => d.Kind == DeadlineKind.MemberCard);
        Assert.Equal(41, item.DaysLeft);
        Assert.Equal(new DateTime(2027, 12, 31), item.DueDate);

        env.Clock.Now = new DateTime(2028, 1, 5, 10, 0, 0);  // изтекъл – остава като просрочен
        Assert.True(Assert.Single(await reminders.GetDeadlinesAsync(14), d => d.Kind == DeadlineKind.MemberCard).IsOverdue);
    }

    [Fact]
    public async Task Consent_RequiresActivation()
    {
        using var env = new TestEnvironment();
        var cards = env.Get<MemberCardService>();
        var m = await env.Get<MemberService>().SaveAsync(new Member { FullName = "Иван", JoinedOn = env.Clock.Today });
        Assert.False(await cards.IsActivatedAsync());
        await Assert.ThrowsAsync<ValidationException>(() => cards.RecordConsentAsync(m.Id, env.Clock.Today, null));
        await Assert.ThrowsAsync<ValidationException>(() => cards.SaveSettingsAsync(new MemberCardSettings(false, "", "", "боклук.боклук", "", "", "", "")));
        await Assert.ThrowsAsync<ValidationException>(() => cards.SaveSettingsAsync(new MemberCardSettings(false, "http://bridge.test", "", "", "", "", "", "")));
        await Assert.ThrowsAsync<ValidationException>(() => cards.SaveSettingsAsync(new MemberCardSettings(true, "", "", Activation(), "", "", "", "")));
        // Хешът (SHA-256, hex) на ключа, поставен по погрешка вместо ключа.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("upload-key-1"))).ToLowerInvariant();
        var ex = await Assert.ThrowsAsync<ValidationException>(() => cards.SaveSettingsAsync(new MemberCardSettings(false, "", hash, "", "", "", "", "")));
        Assert.Contains("хеша", ex.Message);
    }

    [Fact]
    public void VerifierCode_FormatAndHash_MatchBridge()
    {
        var code = MemberCardCrypto.NewVerifierCode();
        Assert.Equal(16, code.Length);
        Assert.All(code, c => Assert.Contains(c, MemberCardCrypto.VerifierAlphabet));
        Assert.NotEqual(code, MemberCardCrypto.NewVerifierCode());
        Assert.Equal("7K3M-Q9TX-2RWD-HB4P", MemberCardCrypto.FormatVerifierCode("7K3MQ9TX2RWDHB4P"));
        // Мостът: sha256hex(normCode(код)) – главни букви, без тирета и интервали.
        const string expected = "02c78c5fdd936f8ee46e0347f7e814f1b8286a73351ff18520fa2de115240f7e";
        Assert.Equal(expected, MemberCardCrypto.HashVerifierCode("7K3MQ9TX2RWDHB4P"));
        Assert.Equal(expected, MemberCardCrypto.HashVerifierCode(" 7k3m-q9tx 2rwd-hb4p "));
    }

    [Fact]
    public async Task Verifiers_AdminOnly_HashOnly_InSnapshot()
    {
        var (env, cards, _, _) = await SetupAsync();
        using var disposeEnv = env;
        await Assert.ThrowsAsync<ValidationException>(() => cards.AddVerifierAsync("  "));

        var (v, code) = await cards.AddVerifierAsync("Мария Иванова");
        Assert.Equal(MemberCardCrypto.HashVerifierCode(code), v.CodeHash);
        Assert.Matches("^[a-z0-9-]{1,40}$", v.Id);
        await Assert.ThrowsAsync<ValidationException>(() => cards.AddVerifierAsync("мария иванова"));
        await cards.AddVerifierAsync("Георги");

        var settingsJson = await env.Get<SettingsService>().GetAsync(MemberCardKeys.Verifiers);
        Assert.DoesNotContain(code, settingsJson);

        var (json, hash1, _) = await cards.BuildSnapshotAsync();
        Assert.DoesNotContain(code, json);
        using (var doc = JsonDocument.Parse(json))
        {
            var list = doc.RootElement.GetProperty("verifiers");
            Assert.Equal(2, list.GetArrayLength());
            Assert.Equal("Георги", list[0].GetProperty("name").GetString());
            Assert.Equal(v.CodeHash, list[1].GetProperty("code").GetString());
        }
        var (empty, _, _) = await cards.BuildSnapshotAsync(empty: true);
        Assert.Equal(0, JsonDocument.Parse(empty).RootElement.GetProperty("verifiers").GetArrayLength());

        env.LoginAs(UserRole.Clerk);
        await Assert.ThrowsAnyAsync<Exception>(() => cards.AddVerifierAsync("Служител"));
        await Assert.ThrowsAnyAsync<Exception>(() => cards.RemoveVerifierAsync(v.Id));
        env.LoginAs(UserRole.Administrator);

        await cards.RemoveVerifierAsync(v.Id);
        var (_, hash2, _) = await cards.BuildSnapshotAsync();
        Assert.NotEqual(hash1, hash2); // премахването променя снимката – изпраща се при следващата синхронизация
        Assert.Single(await cards.ListVerifiersAsync());
    }

    [Fact]
    public async Task Snapshot_OnlyConsentedWithPin_NoPersonalContactData()
    {
        var (env, cards, a, b) = await SetupAsync();
        using var disposeEnv = env;
        Assert.True(await cards.IsActivatedAsync());

        var (json, _, count) = await cards.BuildSnapshotAsync();
        Assert.Equal(0, count);

        await cards.RecordConsentAsync(a.Id, env.Clock.Today, null);
        (json, _, count) = await cards.BuildSnapshotAsync();
        Assert.Equal(0, count); // съгласие без ПИН – още не се изпраща

        var pin = await cards.IssuePinAsync(a.Id);
        await cards.RecordConsentAsync(b.Id, env.Clock.Today, "Петър Колев");
        await cards.IssuePinAsync(b.Id);
        (json, _, count) = await cards.BuildSnapshotAsync();
        Assert.Equal(2, count);
        Assert.DoesNotContain("Тайна", json);
        Assert.DoesNotContain("0888", json);
        Assert.DoesNotContain("example.com", json);
        Assert.DoesNotContain("лично", json);
        Assert.DoesNotContain(pin, json.Replace("pbkdf2", ""));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal(10m, root.GetProperty("dues").GetProperty("amount").GetDecimal());
        Assert.Equal("BG80BNBG96611020345678", root.GetProperty("dues").GetProperty("iban").GetString());
        var first = root.GetProperty("members")[0];
        Assert.Equal(a.Number, first.GetProperty("no").GetInt32());
        Assert.Equal("regular", first.GetProperty("kind").GetString());
        Assert.Equal("2019-02-01", first.GetProperty("since").GetString());
        Assert.True(MemberCardCrypto.VerifyPin(pin, first.GetProperty("pin").GetString()!));
        Assert.Equal(2025, first.GetProperty("paid")[0].GetProperty("year").GetInt32());
        Assert.Equal("supporting", root.GetProperty("members")[1].GetProperty("kind").GetString());

        // Редакция на данните на члена не изтрива съгласието и ПИН-а (пазят се отделно).
        var members = env.Get<MemberService>();
        var edited = (await members.SearchAsync(null, MemberFilter.All, 2026)).Single(m => m.Id == a.Id);
        edited.Phone = "0899";
        await members.SaveAsync(edited);
        Assert.True((await cards.GetAccessAsync(a.Id)).HasPin);

        // Отписан член и оттеглено съгласие изчезват от снимката.
        edited.LeftOn = env.Clock.Today;
        await members.SaveAsync(edited);
        await cards.WithdrawConsentAsync(b.Id);
        (_, _, count) = await cards.BuildSnapshotAsync();
        Assert.Equal(0, count);
        Assert.False((await cards.GetAccessAsync(b.Id)).HasConsent);
        await Assert.ThrowsAsync<ValidationException>(() => cards.IssuePinAsync(b.Id));
        await Assert.ThrowsAsync<ValidationException>(() => cards.RecordConsentAsync(a.Id, env.Clock.Today, null));
    }

    [Fact]
    public async Task Sync_SendsToBridge_SkipsUnchanged_RecordsErrors()
    {
        var (env, cards, a, _) = await SetupAsync();
        using var disposeEnv = env;
        await cards.RecordConsentAsync(a.Id, env.Clock.Today, null);
        await cards.IssuePinAsync(a.Id);

        var r = await cards.SyncAsync();
        Assert.Equal(MemberCardSyncOutcome.Sent, r.Outcome);
        Assert.Equal(1, r.Members);
        var (req, body) = env.Http.Requests.Single();
        Assert.Equal("https://bridge.test/api/members/yavorec/sync", req.RequestUri!.ToString());
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("upload-key-1", req.Headers.Authorization.Parameter);
        Assert.Contains("\"activation\"", body);

        Assert.Equal(MemberCardSyncOutcome.Unchanged, (await cards.SyncAsync()).Outcome);
        Assert.Single(env.Http.Requests);
        env.Clock.Now = env.Clock.Now.AddHours(13);
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome); // напомняне на 12 часа
        await env.Get<MemberService>().PayAsync(a.Id, 2026, 10m, env.Clock.Today, "К-2");
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome); // промяна – веднага
        Assert.Equal(3, env.Http.Requests.Count);

        env.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"Кодът е изтекъл\"}") };
        var failed = await cards.SyncAsync(force: true);
        Assert.Equal(MemberCardSyncOutcome.Failed, failed.Outcome);
        Assert.Contains("Кодът е изтекъл", failed.Message);
        Assert.Contains("Кодът е изтекъл", (await cards.StatusAsync()).LastError);

        env.Http.Respond = _ => throw new HttpRequestException("няма мрежа");
        Assert.Equal(MemberCardSyncOutcome.Failed, (await cards.SyncAsync(force: true)).Outcome);

        env.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync(force: true)).Outcome);
        var status = await cards.StatusAsync();
        Assert.Null(status.LastError);
        Assert.Equal(1, status.LastCount);
    }

    [Fact]
    public async Task Sync_Disabled_SendsNothing_DisableClearsServer()
    {
        var (env, cards, a, _) = await SetupAsync(enable: false);
        using var disposeEnv = env;
        await cards.RecordConsentAsync(a.Id, env.Clock.Today, null);
        await cards.IssuePinAsync(a.Id);
        Assert.Equal(MemberCardSyncOutcome.NotConfigured, (await cards.SyncAsync()).Outcome);
        Assert.Empty(env.Http.Requests);

        var s = await cards.LoadSettingsAsync();
        await cards.SaveSettingsAsync(s with { Enabled = true });
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);

        var r = await cards.DisableAndClearAsync();
        Assert.Equal(MemberCardSyncOutcome.Sent, r.Outcome);
        using var doc = JsonDocument.Parse(env.Http.Requests[^1].Body);
        Assert.Equal(0, doc.RootElement.GetProperty("members").GetArrayLength());
        Assert.False((await cards.LoadSettingsAsync()).Enabled);
        Assert.Equal(MemberCardSyncOutcome.NotConfigured, (await cards.SyncAsync()).Outcome);
    }

    /// <summary>Два члена със съгласие и ПИН, изпратени на сървъра.</summary>
    private static async Task<(TestEnvironment Env, MemberCardService Cards, Member A, Member B)> SentTwoAsync()
    {
        var (env, cards, a, b) = await SetupAsync();
        foreach (var m in new[] { a, b })
        {
            await cards.RecordConsentAsync(m.Id, env.Clock.Today, null);
            await cards.IssuePinAsync(m.Id);
        }
        env.Clock.Now = env.Clock.Now.AddMinutes(1);
        Assert.Equal(2, (await cards.SyncAsync()).Members);
        return (env, cards, a, b);
    }

    private static List<int> Numbers(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("no").GetInt32()).ToList();
    }

    [Fact]
    public async Task WithdrawnConsent_ReachesTheServer_EvenWhenAutomaticSendingIsOff()
    {
        var (env, cards, a, b) = await SentTwoAsync();
        using var disposeEnv = env;
        await cards.SaveSettingsAsync(await cards.LoadSettingsAsync() with { Enabled = false });
        Assert.Equal(MemberCardSyncOutcome.NotConfigured, (await cards.SyncAsync()).Outcome); // няма какво да се изтрива
        Assert.True((await cards.StatusAsync()).HasServerData);

        // Нов член със съгласие не се изпраща при изключено изпращане – само изтриванията стигат до сървъра.
        var c = await env.Get<MemberService>().SaveAsync(new Member { FullName = "Нов Синтетичен Член", JoinedOn = env.Clock.Today });
        await cards.RecordConsentAsync(c.Id, env.Clock.Today, null);
        await cards.IssuePinAsync(c.Id);
        await cards.WithdrawConsentAsync(a.Id);
        Assert.Equal(1, (await cards.StatusAsync()).PendingRemovals);

        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);
        Assert.Equal([b.Number], Numbers(env.Http.Requests[^1].Body));
        Assert.Equal(0, (await cards.StatusAsync()).PendingRemovals);
        var sent = env.Http.Requests.Count;
        Assert.Equal(MemberCardSyncOutcome.NotConfigured, (await cards.SyncAsync()).Outcome);
        Assert.Equal(sent, env.Http.Requests.Count);

        // Отново включено – изпраща се и новият.
        await cards.SaveSettingsAsync(await cards.LoadSettingsAsync() with { Enabled = true });
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);
        Assert.Equal(new[] { b.Number, c.Number }.Order(), Numbers(env.Http.Requests[^1].Body).Order());
    }

    [Fact]
    public async Task WithdrawnConsent_WithoutConnection_StaysVisible_UntilDeletedFromTheServer()
    {
        var (env, cards, a, b) = await SentTwoAsync();
        using var disposeEnv = env;
        env.Http.Respond = _ => throw new HttpRequestException("няма мрежа");
        await cards.WithdrawConsentAsync(a.Id);
        var left = (await env.Get<MemberService>().SearchAsync(null, MemberFilter.All, 2026)).Single(m => m.Id == b.Id);
        left.LeftOn = env.Clock.Today;
        await env.Get<MemberService>().SaveAsync(left);
        Assert.Equal(MemberCardSyncOutcome.Failed, (await cards.SyncAsync()).Outcome);

        Assert.Equal(2, (await cards.StatusAsync()).PendingRemovals);
        var item = Assert.Single(await env.Get<ReminderService>().GetDeadlinesAsync(14), d => d.Kind == DeadlineKind.MemberCard);
        Assert.Contains("чака изтриване от сървъра (2)", item.Title);
        Assert.Contains("Няма връзка", item.Details);

        env.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);
        Assert.Empty(Numbers(env.Http.Requests[^1].Body));
        Assert.DoesNotContain(await env.Get<ReminderService>().GetDeadlinesAsync(14), d => d.Kind == DeadlineKind.MemberCard);
    }

    [Fact]
    public async Task RemovedVerifier_IsRemovedFromTheServer_WhenSendingIsOff()
    {
        var (env, cards, a, b) = await SentTwoAsync();
        using var disposeEnv = env;
        var (v, _) = await cards.AddVerifierAsync("Синтетичен Служител");
        await cards.SyncAsync();
        await cards.SaveSettingsAsync(await cards.LoadSettingsAsync() with { Enabled = false });
        await cards.RemoveVerifierAsync(v.Id);
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);
        using var doc = JsonDocument.Parse(env.Http.Requests[^1].Body);
        Assert.Equal(0, doc.RootElement.GetProperty("verifiers").GetArrayLength());
        Assert.Equal(new[] { a.Number, b.Number }.Order(), Numbers(env.Http.Requests[^1].Body).Order());
    }

    /// <summary>Инсталация, на която изпращането е изключено още от 2.5.1: не е записано кой е на сървъра.</summary>
    [Fact]
    public async Task UpgradeWithSendingAlreadyOff_CleansTheServerOnce()
    {
        var (env, cards, a, b) = await SentTwoAsync();
        using var disposeEnv = env;
        var settings = env.Get<SettingsService>();
        await cards.SaveSettingsAsync(await cards.LoadSettingsAsync() with { Enabled = false });
        await cards.WithdrawConsentAsync(a.Id);
        await settings.SetAsync(MemberCardKeys.Sent, (string?)null);   // както го оставя 2.5.1

        Assert.True((await cards.StatusAsync()).HasServerData);
        Assert.Equal(MemberCardSyncOutcome.Sent, (await cards.SyncAsync()).Outcome);
        Assert.Equal([b.Number], Numbers(env.Http.Requests[^1].Body));
        Assert.Equal(MemberCardSyncOutcome.NotConfigured, (await cards.SyncAsync()).Outcome); // само веднъж
    }

    /// <summary>Изтекъл код: старият сървър отказва всичко (чака изтриване), новият потвърждава изтриването с „removalsApplied“.</summary>
    [Theory]
    [InlineData("{\"error\":\"activation\",\"message\":\"изтекъл\"}", 1)]
    [InlineData("{\"error\":\"activation\",\"message\":\"изтекъл\",\"removalsApplied\":true}", 0)]
    public async Task ExpiredActivation_RemovalIsPending_UnlessTheServerConfirmsIt(string answer, int pending)
    {
        var (env, cards, a, _) = await SentTwoAsync();
        using var disposeEnv = env;
        env.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(answer) };
        await cards.WithdrawConsentAsync(a.Id);
        Assert.Equal(MemberCardSyncOutcome.Failed, (await cards.SyncAsync()).Outcome);
        var status = await cards.StatusAsync();
        Assert.Equal(pending, status.PendingRemovals);
        Assert.Contains("изтекъл", status.LastError);
    }

    [Fact]
    public async Task ClearingTheServer_WithoutKey_IsNotReportedAsDone()
    {
        var (env, cards, _, _) = await SentTwoAsync();
        using var disposeEnv = env;
        await env.Get<SettingsService>().SetAsync(MemberCardKeys.UploadKey, "");
        var r = await cards.DisableAndClearAsync();
        Assert.Equal(MemberCardSyncOutcome.Failed, r.Outcome);
        Assert.True((await cards.StatusAsync()).HasServerData);
    }

    [Fact]
    public async Task Snapshot_HasOnlyTheYearsTheCardShows()
    {
        var (env, cards, a, _) = await SentTwoAsync();
        using var disposeEnv = env;
        var members = env.Get<MemberService>();
        foreach (var year in Enumerable.Range(2019, 6)) await members.PayAsync(a.Id, year, 10m, env.Clock.Today, null);
        using var doc = JsonDocument.Parse((await cards.BuildSnapshotAsync()).Json);
        var years = doc.RootElement.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("no").GetInt32() == a.Number)
            .GetProperty("paid").EnumerateArray().Select(p => p.GetProperty("year").GetInt32()).ToList();
        Assert.Equal([2021, 2022, 2023, 2024, 2025], years); // 2026 – 5 … миналата година; за текущата още не е платено
    }

    [Fact]
    public void BridgeSettings_StayOnThisComputer_OnRestore()
    {
        Assert.Contains("memberscard.", BackupService.LocalSettingPrefixes);
        Assert.StartsWith("memberscard.", MemberCardKeys.UploadKey);
        Assert.StartsWith("memberscard.", MemberCardKeys.Url);
        Assert.False(MemberCardKeys.Activation.StartsWith("memberscard."));
    }
}
