using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EpsonAM5000Monitor;

internal static class PortableConfigManager
{
    private const int MagicVersion = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 200_000;
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("MPMCFG01");

    public sealed class PortablePreferences
    {
        public string Language { get; set; } = "Հայերեն";
        public int PollMinutes { get; set; } = 1;
        public List<string> ReportTimes { get; set; } = ["09:00", "12:00", "15:00", "18:00"];
        public bool EmailEnabled { get; set; }
        public string SmtpHost { get; set; } = "smtp.gmail.com";
        public int SmtpPort { get; set; } = 587;
        public string SmtpUser { get; set; } = "";
        public string SmtpPassword { get; set; } = "";
        public string EmailRecipient { get; set; } = "";
        public string EmailSendTime { get; set; } = "09:00";
        public string UpdateUrl { get; set; } = "";
        public string GitHubToken { get; set; } = "";
        public bool SheetsSyncEnabled { get; set; }
        public string SheetsWebAppUrl { get; set; } = "";
        public string SheetsSecret { get; set; } = "";
    }

    public sealed class PortablePrinter
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        public string QueueMatch { get; set; } = "";
        public string PrinterType { get; set; } = MonitorService.PrinterTypes.EpsonAmSeries;
        public string SnmpCommunity { get; set; } = "public";
        public string WebConfigUsername { get; set; } = "";
        public string WebConfigPassword { get; set; } = "";
    }

    public sealed class PortableBundle
    {
        public int SchemaVersion { get; set; } = MagicVersion;
        public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
        public PortablePreferences Preferences { get; set; } = new();
        public List<PortablePrinter> Printers { get; set; } = [];
        public Dictionary<string, string>? DataFilesBase64 { get; set; }
    }

    public static void ExportToFile(string path, PortableBundle bundle, string passphrase, bool includeDataFiles)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < 6)
            throw new ArgumentException(AppText.Pick(
                "Գաղտնաբառը պետք է լինի առնվազն 6 նիշ։",
                "Passphrase must be at least 6 characters long."));

        if (includeDataFiles)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var dir = AppStorage.DirectoryPath;
            foreach (var name in new[] { "daily_report.csv", "job_history.json", "state.json" })
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full))
                    files[name] = Convert.ToBase64String(File.ReadAllBytes(full));
            }
            bundle.DataFilesBase64 = files;
        }
        else
        {
            bundle.DataFilesBase64 = null;
        }

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(bundle);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);
        try
        {
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagSize];
            using (var aes = new AesGcm(key, TagSize))
                aes.Encrypt(nonce, plaintext, ciphertext, tag, MagicHeader);

            using var output = File.Create(path);
            output.Write(MagicHeader);
            output.Write(salt);
            output.Write(nonce);
            output.Write(tag);
            output.Write(ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static PortableBundle ImportFromFile(string path, string passphrase)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(AppText.Pick("Կարգավորումների փաթեթը չգտնվեց։", "Settings bundle file was not found."), path);
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException(AppText.Pick("Մուտքագրեք փաթեթի գաղտնաբառը։", "Enter the bundle passphrase."));

        var raw = File.ReadAllBytes(path);
        var minLength = MagicHeader.Length + SaltSize + NonceSize + TagSize;
        if (raw.Length <= minLength || !raw.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            throw new InvalidDataException(AppText.Pick(
                "Ընտրված ֆայլը վավեր կարգավորումների փաթեթ (.mpmcfg) չէ։",
                "The selected file is not a valid settings bundle (.mpmcfg)."));

        var pos = MagicHeader.Length;
        var salt = raw.AsSpan(pos, SaltSize); pos += SaltSize;
        var nonce = raw.AsSpan(pos, NonceSize); pos += NonceSize;
        var tag = raw.AsSpan(pos, TagSize); pos += TagSize;
        var ciphertext = raw.AsSpan(pos);

        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, ciphertext, tag, plaintext, MagicHeader);

            var bundle = JsonSerializer.Deserialize<PortableBundle>(plaintext)
                ?? throw new InvalidDataException(AppText.Pick("Փաթեթը դատարկ է կամ վնասված։", "Bundle is empty or invalid."));
            if (bundle.SchemaVersion != MagicVersion)
                throw new InvalidDataException(AppText.Pick("Փաթեթի տարբերակը չի աջակցվում։", "Unsupported bundle schema version."));
            return bundle;
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException(AppText.Pick(
                "Գաղտնաբառը սխալ է կամ ֆայլը վնասված է։",
                "Wrong passphrase or corrupted settings bundle."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static void RestoreDataFiles(Dictionary<string, string> dataFilesBase64)
    {
        var dir = AppStorage.DirectoryPath;
        Directory.CreateDirectory(dir);
        foreach (var (name, b64) in dataFilesBase64)
        {
            if (name is not ("daily_report.csv" or "job_history.json" or "state.json")) continue;
            var destination = Path.Combine(dir, name);
            var temp = destination + ".tmp";
            File.WriteAllBytes(temp, Convert.FromBase64String(b64));
            File.Move(temp, destination, overwrite: true);
        }
    }
}
