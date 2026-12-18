using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Chitalium.Core;

namespace Chitalium.KeyGen;

/// <summary>
/// CHITALIUM KeyGen – издаване на лицензионни ключове. Използва се САМО от притежателя на правата,
/// на неговия компютър. Тайният ключ никога не напуска този компютър и не се качва в GitHub.
/// </summary>
public static class Program
{
    private const string PrivateKeyFile = "private-key.pem";
    private const string PublicKeyFile = "public-key.txt";
    private const string LedgerFile = "issued-licenses.csv";
    private const string PasswordEnv = "CHITALIUM_KEYGEN_PASSWORD";
    private const int MinPasswordLength = 12;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            Console.InputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // пренасочен вход
        }

        // Стартиране с двоен клик: меню, вместо прозорецът да се затвори веднага.
        if (args.Length == 0 && !Console.IsInputRedirected) return Interactive();
        return Run(args);
    }

    private static int Run(string[] args)
    {
        try
        {
            var opts = Options.Parse(args);
            return opts.Command switch
            {
                "init" => Init(opts),
                "issue" => Issue(opts),
                "verify" => Verify(opts),
                "list" => List(opts),
                "pubkey" => PubKey(opts),
                "members" => Members(opts),
                _ => Help(),
            };
        }
        catch (KeyGenException ex)
        {
            Error(ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException or IOException)
        {
            Error(ex.Message);
            return 1;
        }
    }

    private static int Interactive()
    {
        Console.Title = "CHITALIUM KeyGen";
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("==============  CHITALIUM KeyGen  ==============");
            Console.WriteLine($" Папка: {new Options().Dir}");
            Console.WriteLine();
            Console.WriteLine("  1. Създай двойката ключове (еднократно, първи път)");
            Console.WriteLine("  2. Издай лицензионен ключ за клиент");
            Console.WriteLine("  3. Покажи публичния ключ");
            Console.WriteLine("  4. Списък на издадените ключове");
            Console.WriteLine("  5. Провери файл .lic");
            Console.WriteLine("  6. Отвори папката с ключовете");
            Console.WriteLine("  7. Код за активация на електронната членска карта");
            Console.WriteLine("  0. Изход");
            Console.Write("Изберете: ");
            var choice = Console.ReadLine()?.Trim();
            Console.WriteLine();
            switch (choice)
            {
                case "1":
                    Run(["init"]);
                    break;
                case "2":
                {
                    var code = Ask("Код на инсталацията (напр. 7K2M-QX9D-4HFA-0RTB): ");
                    var customer = Ask("Наименование на клиента: ");
                    var expires = Ask("Валиден до (гггг-мм-дд, празно = безсрочен): ");
                    var note = Ask("Бележка (напр. номер на фактура, може празно): ");
                    var a = new List<string> { "issue", "--code", code, "--customer", customer };
                    if (expires.Length > 0) a.AddRange(["--expires", expires]);
                    if (note.Length > 0) a.AddRange(["--note", note]);
                    if (Run([.. a]) != 0 && Ask("Ако за този код вече има издаден ключ и искате нов, напишете ДА: ").Equals("ДА", StringComparison.OrdinalIgnoreCase))
                        Run([.. a, "--force"]);
                    break;
                }
                case "3":
                    Run(["pubkey"]);
                    break;
                case "4":
                    Run(["list"]);
                    break;
                case "5":
                {
                    var file = Ask("Път до файла .lic (може да го провлачите тук): ").Trim('"');
                    var code = Ask("Код на инсталацията за сверяване (може празно): ");
                    Run(code.Length > 0 ? ["verify", "--file", file, "--code", code] : ["verify", "--file", file]);
                    break;
                }
                case "6":
                {
                    var dir = new Options().Dir;
                    Directory.CreateDirectory(dir);
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
                    }
                    catch (Exception)
                    {
                        Console.WriteLine(dir);
                    }
                    break;
                }
                case "7":
                {
                    var org = Ask("Код на организацията (напр. yavorec): ");
                    var expires = Ask("Валиден до (гггг-мм-дд): ");
                    Run(["members", "--org", org, "--expires", expires]);
                    break;
                }
                case "0" or null:
                    return 0;
                default:
                    Console.WriteLine("Непозната команда.");
                    break;
            }
            Console.WriteLine();
            Console.Write("Натиснете Enter за връщане в менюто...");
            Console.ReadLine();
        }
    }

    private static string Ask(string prompt)
    {
        Console.Write(prompt);
        return (Console.ReadLine() ?? "").Trim();
    }

    private static int Help()
    {
        Console.WriteLine("""
            CHITALIUM KeyGen – издаване на лицензионни ключове

            Команди:
              init                               Създава двойката ключове (еднократно).
              issue --code <код> --customer <име> [--expires <гггг-мм-дд>] [--note <бележка>] [--force]
                                                 Издава ключ за инсталация с дадения код.
              verify (--key <ключ> | --file <файл.lic>) [--code <код>]
                                                 Проверява ключ.
              list                               Регистър на издадените ключове.
              pubkey                             Показва публичния ключ (за вграждане в програмата).
              members --org <код> --expires <гггг-мм-дд>
                                                 Код за активация на електронната членска карта
                                                 (същият код се проверява и от моста в chyavorec.org).

            Общи параметри:
              --dir <папка>   Папка с ключовете и регистъра. По подразбиране: %CHITALIUM_KEYGEN_DIR%
                              или Документи\CHITALIUM-KeyGen.
              Паролата на тайния ключ се въвежда при поискване или от променливата CHITALIUM_KEYGEN_PASSWORD.

            Пример:
              Chitalium.KeyGen issue --code 7K2M-QX9D-4HFA-0RTB --customer "НЧ „Васил Левски – 1922“, с. Яворец"
            """);
        return 0;
    }

    // ------------------------------------------------------------ init

    private static int Init(Options o)
    {
        var dir = o.Dir;
        Directory.CreateDirectory(dir);
        var priv = Path.Combine(dir, PrivateKeyFile);
        if (File.Exists(priv))
            throw new KeyGenException($"Вече има таен ключ в {priv}. Няма да бъде презаписан – ако го смените, всички издадени ключове ще спрат да работят.");

        Console.WriteLine("Създаване на нова двойка ключове ECDSA P-256.");
        Console.WriteLine($"Изберете парола за тайния ключ (поне {MinPasswordLength} знака). Без нея ключът не може да се използва.");
        var password = Environment.GetEnvironmentVariable(PasswordEnv) is { Length: > 0 } envPass ? envPass : ReadPassword("Парола: ");
        if (password.Length < MinPasswordLength) throw new KeyGenException($"Паролата трябва да е поне {MinPasswordLength} знака.");
        if (Environment.GetEnvironmentVariable(PasswordEnv) is not { Length: > 0 } && ReadPassword("Повторете паролата: ") != password)
            throw new KeyGenException("Паролите не съвпадат.");

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = ecdsa.ExportEncryptedPkcs8PrivateKeyPem(password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
        var pub = Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo());

        WriteNew(priv, pem);
        File.WriteAllText(Path.Combine(dir, PublicKeyFile), pub + Environment.NewLine);

        Success($"Тайният ключ е записан (криптиран с паролата): {priv}");
        Console.WriteLine();
        Console.WriteLine("ПУБЛИЧЕН КЛЮЧ (не е тайна – вгражда се в програмата):");
        Console.WriteLine(pub);
        Console.WriteLine($"Отпечатък: {LicenseVerifier.Fingerprint(pub)}");
        Console.WriteLine();
        Warn("""
            ВАЖНО:
             1. Направете поне 2 копия на файла private-key.pem (напр. на две флашки, съхранявани отделно).
                Ако го загубите, няма да можете да издавате ключове за вече продадената версия.
             2. Запомнете паролата или я пазете в мениджър на пароли – не в същата папка.
             3. Никога не качвайте private-key.pem в GitHub, имейл или облак без допълнително криптиране.
             4. Изпратете само ПУБЛИЧНИЯ ключ (горе), за да бъде вграден в програмата.
            """);
        return 0;
    }

    // ------------------------------------------------------------ issue

    private static int Issue(Options o)
    {
        var code = o.Require("code");
        var customer = o.Require("customer").Trim();
        var installationId = LicenseCodec.ParseInstallationCode(code);
        DateOnly? expires = null;
        if (o.Get("expires") is { } exp)
        {
            if (!DateOnly.TryParseExact(exp, ["yyyy-MM-dd", "dd.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                throw new KeyGenException("Датата --expires трябва да е във формат гггг-мм-дд (напр. 2027-12-31).");
            expires = d;
        }

        var ledger = Ledger.Load(Path.Combine(o.Dir, LedgerFile));
        var normalizedCode = LicenseCodec.FormatInstallationCode(installationId);
        var previous = ledger.Rows.Where(r => r.Code == normalizedCode).ToList();
        if (previous.Count > 0 && !o.Has("force"))
            throw new KeyGenException($"За инсталация {normalizedCode} вече е издаден ключ {string.Join(", ", previous.Select(p => p.Serial))} " +
                                      $"({previous[^1].Customer}). Същият ключ работи при преинсталиране на същия компютър. " +
                                      "Ако все пак искате нов ключ, добавете --force.");

        using var key = LoadPrivateKey(o.Dir);
        var data = new LicenseData(installationId, ledger.NextSerial, DateOnly.FromDateTime(DateTime.Today), expires, customer);
        var payload = LicenseCodec.EncodePayload(data);
        var signature = key.SignData(LicenseCodec.SigningInput(payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var keyText = LicenseCodec.FormatKey(payload, signature);

        // Контролна проверка с публичния ключ, преди ключът да бъде предаден на клиента.
        var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var check = LicenseVerifier.Verify(keyText, pub);
        if (check.Serial != data.Serial || !check.InstallationId.SequenceEqual(installationId))
            throw new KeyGenException("Контролната проверка на ключа е неуспешна. Ключът НЕ е издаден.");

        var licDir = Path.Combine(o.Dir, "licenses");
        Directory.CreateDirectory(licDir);
        var licFile = Path.Combine(licDir, $"{data.SerialText} {SafeFileName(customer)}.lic");
        WriteNew(licFile, LicFile(data, keyText));
        ledger.Append(new LedgerRow(data.SerialText, data.IssuedOn, normalizedCode, customer, expires, o.Get("note") ?? "", LicenseVerifier.Fingerprint(pub)));

        Success($"Издаден ключ {data.SerialText} за „{customer}“ (инсталация {normalizedCode}, " +
                (expires is { } e ? $"валиден до {e:dd.MM.yyyy})" : "безсрочен)"));
        Console.WriteLine();
        Console.WriteLine(keyText);
        Console.WriteLine();
        Console.WriteLine($"Файл за изпращане на клиента: {licFile}");
        return 0;
    }

    // ------------------------------------------------------------ verify / list / pubkey

    private static int Verify(Options o)
    {
        var text = o.Get("key") ?? (o.Get("file") is { } f ? File.ReadAllText(f) : throw new KeyGenException("Посочете --key или --file."));
        var pub = ReadPublicKey(o.Dir);
        var lic = LicenseVerifier.Verify(text, pub);
        Success("Подписът е валиден.");
        Console.WriteLine($"  Сериен №:         {lic.SerialText}");
        Console.WriteLine($"  Клиент:           {lic.Customer}");
        Console.WriteLine($"  Инсталация:       {lic.InstallationCode}");
        Console.WriteLine($"  Издаден:          {lic.IssuedOn:dd.MM.yyyy}");
        Console.WriteLine($"  Валиден до:       {(lic.ExpiresOn is { } e ? e.ToString("dd.MM.yyyy") : "безсрочен")}");
        if (o.Get("code") is { } code)
        {
            var id = LicenseCodec.ParseInstallationCode(code);
            if (!id.SequenceEqual(lic.InstallationId))
            {
                Error($"Ключът НЕ е за инсталация {LicenseCodec.FormatInstallationCode(id)}.");
                return 2;
            }
            Success("Ключът е за посочената инсталация.");
        }
        return 0;
    }

    private static int List(Options o)
    {
        var ledger = Ledger.Load(Path.Combine(o.Dir, LedgerFile));
        if (ledger.Rows.Count == 0)
        {
            Console.WriteLine("Няма издадени ключове.");
            return 0;
        }
        foreach (var r in ledger.Rows)
            Console.WriteLine($"{r.Serial}  {r.IssuedOn:dd.MM.yyyy}  {r.Code}  {(r.ExpiresOn is { } e ? "до " + e.ToString("dd.MM.yyyy") : "безсрочен"),-14}  {r.Customer}" +
                              (r.Note.Length > 0 ? $"  ({r.Note})" : ""));
        Console.WriteLine($"Общо: {ledger.Rows.Count}");
        return 0;
    }

    private static int Members(Options o)
    {
        var org = o.Require("org").Trim().ToLowerInvariant();
        if (!System.Text.RegularExpressions.Regex.IsMatch(org, "^[a-z0-9-]{2,40}$"))
            throw new KeyGenException("Кодът на организацията може да съдържа само малки латински букви, цифри и тире (2–40 знака).");
        if (!DateOnly.TryParseExact(o.Require("expires"), ["yyyy-MM-dd", "dd.MM.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires))
            throw new KeyGenException("Датата --expires трябва да е във формат гггг-мм-дд (напр. 2027-12-31).");
        if (expires < DateOnly.FromDateTime(DateTime.Today)) throw new KeyGenException("Датата --expires е в миналото.");

        using var key = LoadPrivateKey(o.Dir);
        var code = MemberCardCrypto.CreateActivation(key, org, expires);
        var check = MemberCardCrypto.VerifyActivation(code, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), DateOnly.FromDateTime(DateTime.Today));
        if (!check.IsValid || check.Org != org) throw new KeyGenException("Контролната проверка на кода е неуспешна. Кодът НЕ е издаден.");

        Success($"Код за активация на електронната членска карта за „{org}“, валиден до {expires:dd.MM.yyyy}:");
        Console.WriteLine();
        Console.WriteLine(code);
        Console.WriteLine();
        Console.WriteLine("Въвежда се в CHITALIUM: Настройки → Електронна членска карта.");
        return 0;
    }

    private static int PubKey(Options o)
    {
        var pub = ReadPublicKey(o.Dir);
        Console.WriteLine(pub);
        Console.WriteLine($"Отпечатък: {LicenseVerifier.Fingerprint(pub)}");
        return 0;
    }

    // ------------------------------------------------------------ помощни

    private static ECDsa LoadPrivateKey(string dir)
    {
        var path = Path.Combine(dir, PrivateKeyFile);
        if (!File.Exists(path)) throw new KeyGenException($"Не е намерен таен ключ в {path}. Изпълнете първо „init“ или посочете --dir.");
        var password = Environment.GetEnvironmentVariable(PasswordEnv) is { Length: > 0 } p ? p : ReadPassword("Парола на тайния ключ: ");
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromEncryptedPem(File.ReadAllText(path), password);
            return ecdsa;
        }
        catch (CryptographicException)
        {
            ecdsa.Dispose();
            throw new KeyGenException("Грешна парола или повреден файл с тайния ключ.");
        }
    }

    private static string ReadPublicKey(string dir)
    {
        var path = Path.Combine(dir, PublicKeyFile);
        if (!File.Exists(path)) throw new KeyGenException($"Не е намерен публичен ключ в {path}.");
        return File.ReadAllText(path).Trim();
    }

    private static string LicFile(LicenseData d, string key)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# CHITALIUM – лицензионен ключ");
        sb.AppendLine($"# Лицензиран на: {d.Customer}");
        sb.AppendLine($"# Сериен №: {d.SerialText}");
        sb.AppendLine($"# Код на инсталацията: {d.InstallationCode}");
        sb.AppendLine($"# Издаден: {d.IssuedOn:dd.MM.yyyy}   Валиден до: {(d.ExpiresOn is { } e ? e.ToString("dd.MM.yyyy") : "безсрочен")}");
        sb.AppendLine("# Активиране: CHITALIUM → Система → Лиценз → „Зареди от файл…“");
        foreach (var chunk in key.Chunk(72)) sb.AppendLine(new string(chunk));
        return sb.ToString();
    }

    private static void WriteNew(string path, string content)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var w = new StreamWriter(fs, new UTF8Encoding(false));
        w.Write(content);
    }

    private static string SafeFileName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['"', '„', '“', '<', '>', '|', ':', '*', '?', '\\', '/']).ToHashSet();
        var clean = new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60] : clean;
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) sb.Length--;
                continue;
            }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }

    private static void Success(string m) => Write(ConsoleColor.Green, m);
    private static void Warn(string m) => Write(ConsoleColor.Yellow, m);
    private static void Error(string m) => Write(ConsoleColor.Red, "Грешка: " + m);

    private static void Write(ConsoleColor c, string m)
    {
        var old = Console.ForegroundColor;
        Console.ForegroundColor = c;
        Console.WriteLine(m);
        Console.ForegroundColor = old;
    }
}

public sealed class KeyGenException(string message) : Exception(message);

internal sealed class Options
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    public string Command { get; private set; } = "help";

    public string Dir => Get("dir") ?? (Environment.GetEnvironmentVariable("CHITALIUM_KEYGEN_DIR") is { Length: > 0 } env
        ? env
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs ? docs : Environment.CurrentDirectory,
            "CHITALIUM-KeyGen"));

    public static Options Parse(string[] args)
    {
        var o = new Options();
        var hasCommand = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--"))
            {
                if (hasCommand) throw new KeyGenException($"Неочакван параметър „{args[i]}“.");
                o.Command = args[i].ToLowerInvariant();
                hasCommand = true;
                continue;
            }
            var name = args[i][2..];
            string? value = null;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) value = args[++i];
            o._values[name] = value;
        }
        return o;
    }

    public string? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;
    public bool Has(string name) => _values.ContainsKey(name);
    public string Require(string name) => Get(name) is { Length: > 0 } v ? v : throw new KeyGenException($"Липсва параметър --{name}.");
}

internal sealed record LedgerRow(string Serial, DateOnly IssuedOn, string Code, string Customer, DateOnly? ExpiresOn, string Note, string KeyFingerprint);

/// <summary>Регистър на издадените ключове (CSV, отваря се с Excel). Пази се заедно с тайния ключ.</summary>
internal sealed class Ledger
{
    private const string Header = "Сериен №;Издаден;Код на инсталацията;Клиент;Валиден до;Бележка;Отпечатък на ключа";
    private readonly string _path;
    public List<LedgerRow> Rows { get; } = [];

    private Ledger(string path) => _path = path;

    public uint NextSerial => Rows.Count == 0 ? 1 : Rows.Max(r => uint.Parse(r.Serial.AsSpan(4), CultureInfo.InvariantCulture)) + 1;

    public static Ledger Load(string path)
    {
        var l = new Ledger(path);
        if (!File.Exists(path)) return l;
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8).Skip(1).Where(x => x.Trim().Length > 0))
        {
            var f = SplitCsv(line);
            if (f.Count < 7) throw new KeyGenException($"Повреден ред в регистъра {path}: {line}");
            l.Rows.Add(new LedgerRow(f[0], DateOnly.ParseExact(f[1], "yyyy-MM-dd", CultureInfo.InvariantCulture), f[2], f[3],
                f[4].Length > 0 ? DateOnly.ParseExact(f[4], "yyyy-MM-dd", CultureInfo.InvariantCulture) : null, f[5], f[6]));
        }
        return l;
    }

    public void Append(LedgerRow r)
    {
        var exists = File.Exists(_path);
        using var w = new StreamWriter(_path, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !exists));
        if (!exists) w.WriteLine(Header);
        w.WriteLine(string.Join(';', new[]
        {
            r.Serial, r.IssuedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.Code, r.Customer,
            r.ExpiresOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", r.Note, r.KeyFingerprint,
        }.Select(Quote)));
        Rows.Add(r);
    }

    private static string Quote(string s) => s.IndexOfAny([';', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static List<string> SplitCsv(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';')
            {
                result.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }
}
