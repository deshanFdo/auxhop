using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioSwitch.Linux.LinuxCore;

internal sealed class LinuxSettings
{
    private static readonly byte[] AssociatedData =
        Encoding.UTF8.GetBytes("AudioSwitch.Linux::Settings::v1");

    public static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AuxHop");

    public static string WaveDockConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WaveDock");

    public static string LegacyConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AudioSwitch");

    private static string EncryptedPath => Path.Combine(ConfigDir, "settings.dat");
    private static string BackupEncryptedPath => Path.Combine(ConfigDir, "settings.dat.bak");
    private static string KeyPath => Path.Combine(ConfigDir, ".key");

    public bool ShowMediaPlayer { get; set; } = true;
    public bool ShowBatteryPage { get; set; } = true;
    public bool ShowScreenBrightness { get; set; } = false;
    public bool MuteInactiveDevices { get; set; } = true;
    public bool HideMusicToTray { get; set; } = true;
    public bool UseYouTubeMusicDefault { get; set; } = false;
    public int SyncDelayMs { get; set; } = 170;
    public string DockAnchor { get; set; } = "TopCenter";
    public int? CustomPosX { get; set; }
    public int? CustomPosY { get; set; }
    public Dictionary<string, int> DisplayBrightnessLevels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private void Normalize()
    {
        SyncDelayMs = Math.Clamp(SyncDelayMs, 0, 350);
        DockAnchor = LinuxWindowPlacementService.AnchorToSettingString(
            LinuxWindowPlacementService.ParseAnchor(DockAnchor));

        var clean = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (DisplayBrightnessLevels != null)
        {
            foreach (var kv in DisplayBrightnessLevels)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    clean[kv.Key] = Math.Clamp(kv.Value, 0, 100);
                }
            }
        }
        DisplayBrightnessLevels = clean;
    }

    private static LinuxSettings? TryLoadFromEncryptedPath(string path, byte[] key)
    {
        if (!File.Exists(path)) return null;
        byte[] blob = File.ReadAllBytes(path);
        byte[]? plain = DecryptWithAad(key, blob, AssociatedData);
        if (plain == null) return null;
        var loaded = JsonSerializer.Deserialize(plain, LinuxSettingsJsonContext.Default.LinuxSettings);
        loaded?.Normalize();
        return loaded;
    }

    public static LinuxSettings Load()
    {
        try
        {
            if (!File.Exists(KeyPath))
            {
                return TryMigrateWaveDock() ?? new LinuxSettings();
            }

            byte[] key = Convert.FromBase64String(File.ReadAllText(KeyPath, Encoding.UTF8).Trim());
            var primary = TryLoadFromEncryptedPath(EncryptedPath, key);
            if (primary != null) return primary;

            var backup = TryLoadFromEncryptedPath(BackupEncryptedPath, key);
            if (backup != null)
            {
                backup.Save();
                return backup;
            }

            return TryMigrateWaveDock() ?? new LinuxSettings();
        }
        catch
        {
            // Tampered or corrupt encrypted payload safely falls back to defaults
            return new LinuxSettings();
        }
    }

    private static LinuxSettings? TryMigrateWaveDock()
    {
        string waveDockEnc = Path.Combine(WaveDockConfigDir, "settings.dat");
        string waveDockKey = Path.Combine(WaveDockConfigDir, ".key");
        if (!File.Exists(waveDockEnc) || !File.Exists(waveDockKey)) return null;

        byte[] legacyKey = Convert.FromBase64String(File.ReadAllText(waveDockKey, Encoding.UTF8).Trim());
        var migrated = TryLoadFromEncryptedPath(waveDockEnc, legacyKey);
        migrated?.Save();
        return migrated;
    }

    public void Save()
    {
        string tempPath = EncryptedPath + ".tmp";
        try
        {
            Normalize();
            Directory.CreateDirectory(ConfigDir);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this, LinuxSettingsJsonContext.Default.LinuxSettings);
            byte[] output = EncryptWithAad(GetOrCreateKey(), plain, AssociatedData);
            File.WriteAllBytes(tempPath, output);
            RestrictOwnerOnly(tempPath, readOnly: false);

            if (File.Exists(EncryptedPath))
            {
                try { File.Copy(EncryptedPath, BackupEncryptedPath, overwrite: true); } catch { }
            }
            File.Move(tempPath, EncryptedPath, overwrite: true);
            RestrictOwnerOnly(EncryptedPath, readOnly: false);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public static byte[] EncryptWithAad(byte[] key, byte[] plain, byte[] aad)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] cipher = new byte[plain.Length];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag, aad);

        byte[] output = new byte[12 + 16 + cipher.Length];
        nonce.CopyTo(output, 0);
        tag.CopyTo(output, 12);
        cipher.CopyTo(output, 28);
        return output;
    }

    public static byte[]? DecryptWithAad(byte[] key, byte[] blob, byte[] aad)
    {
        if (key.Length != 32 || blob.Length < 28) return null;

        ReadOnlySpan<byte> nonce = blob.AsSpan(0, 12);
        ReadOnlySpan<byte> tag = blob.AsSpan(12, 16);
        ReadOnlySpan<byte> cipher = blob.AsSpan(28);
        byte[] plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain, aad);
        return plain;
    }

    public static byte[] GetOrCreateKey()
    {
        if (File.Exists(KeyPath))
        {
            try
            {
                byte[] existing = Convert.FromBase64String(File.ReadAllText(KeyPath, Encoding.UTF8).Trim());
                if (existing.Length == 32) return existing;
            }
            catch { }
        }

        byte[] key = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(KeyPath, Convert.ToBase64String(key), Encoding.UTF8);
        RestrictOwnerOnly(KeyPath, readOnly: false);
        return key;
    }

    public static void RestrictOwnerOnly(string filePath, bool readOnly)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(
                    filePath,
                    readOnly
                        ? UnixFileMode.UserRead
                        : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
    }
}

[JsonSourceGenerationOptions(
    MaxDepth = 16,
    ReadCommentHandling = JsonCommentHandling.Disallow,
    AllowTrailingCommas = false)]
[JsonSerializable(typeof(LinuxSettings))]
internal partial class LinuxSettingsJsonContext : JsonSerializerContext
{
}
