using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioSwitch.AudioCore;

internal sealed class IslandSettings
{
    private const uint CryptProtectUiForbidden = 0x01;

    private static readonly byte[] DpapiEntropy =
        Encoding.UTF8.GetBytes("AudioSwitch::ProtectedSettings::v1");

    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AuxHop");

    private static readonly string WaveDockLegacySettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WaveDock");

    private static readonly string LegacySettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AudioSwitch");

    private static readonly string EncryptedSettingsPath = Path.Combine(SettingsDir, "settings.dat");
    private static readonly string BackupEncryptedSettingsPath = Path.Combine(SettingsDir, "settings.dat.bak");
    private static readonly string WaveDockEncryptedPath = Path.Combine(WaveDockLegacySettingsDir, "settings.dat");
    private static readonly string LegacyEncryptedPath = Path.Combine(LegacySettingsDir, "settings.dat");
    private static readonly string LegacyPlainPath = Path.Combine(LegacySettingsDir, "settings.json");

    public bool ShowMediaPlayer { get; set; } = true;
    public bool ShowLaptopBattery { get; set; } = true;
    public bool ShowBluetoothBatteries { get; set; } = true;
    public bool ShowSystemStats { get; set; } = true;
    public bool ShowScreenBrightness { get; set; } = false;
    public bool ShowSpeakersCard { get; set; } = true;
    public bool ShowMultiOutput { get; set; } = true;
    public bool ShowPillEqualizer { get; set; } = true;
    public bool ShowPillMediaTitle { get; set; } = true;
    public bool ShowPillBattery { get; set; } = true;
    public bool MuteInactiveDevices { get; set; } = true;
    public bool HardDisableAux { get; set; } = false;
    public bool ShowAuxJackMic { get; set; } = false;
    public bool HideSpotifyToTray { get; set; } = true;
    public bool UseYouTubeMusicDefault { get; set; } = false;
    public string LastYtMusicWatchUrl { get; set; } = string.Empty;
    public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;
    public SurfaceTheme Theme { get; set; } = SurfaceTheme.MatteObsidian;
    public AccentPreset Accent { get; set; } = AccentPreset.Vermilion;
    public Dictionary<string, int> DisplayBrightnessLevels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions SafeJsonOptions = new()
    {
        MaxDepth = 16,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private void Normalize()
    {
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

    private static IslandSettings? TryLoadEncryptedFile(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] protectedBytes = File.ReadAllBytes(path);
        byte[]? plain = UnprotectBytes(protectedBytes);
        if (plain == null) return null;
        var loaded = JsonSerializer.Deserialize<IslandSettings>(plain, SafeJsonOptions);
        loaded?.Normalize();
        return loaded;
    }

    public static IslandSettings Load()
    {
        try
        {
            var primary = TryLoadEncryptedFile(EncryptedSettingsPath);
            if (primary != null) return primary;

            var backup = TryLoadEncryptedFile(BackupEncryptedSettingsPath);
            if (backup != null)
            {
                backup.Save();
                return backup;
            }

            var waveDock = TryLoadEncryptedFile(WaveDockEncryptedPath);
            if (waveDock != null)
            {
                waveDock.Save();
                return waveDock;
            }

            var legacy = TryLoadEncryptedFile(LegacyEncryptedPath);
            if (legacy != null)
            {
                legacy.Save();
                return legacy;
            }

            if (File.Exists(LegacyPlainPath))
            {
                string json = File.ReadAllText(LegacyPlainPath, Encoding.UTF8);
                var migrated = JsonSerializer.Deserialize<IslandSettings>(json, SafeJsonOptions) ?? new IslandSettings();
                migrated.Normalize();
                migrated.Save();
                return migrated;
            }
        }
        catch
        {
            // Tampered or unreadable encrypted payload safely falls back to clean defaults
        }
        return new IslandSettings();
    }

    public void Save()
    {
        string tempPath = EncryptedSettingsPath + ".tmp";
        try
        {
            Normalize();
            Directory.CreateDirectory(SettingsDir);
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this, WriteJsonOptions);
            byte[]? protectedBytes = ProtectBytes(plain);
            if (protectedBytes != null)
            {
                File.WriteAllBytes(tempPath, protectedBytes);
                if (File.Exists(EncryptedSettingsPath))
                {
                    try { File.Copy(EncryptedSettingsPath, BackupEncryptedSettingsPath, overwrite: true); } catch { }
                }
                File.Move(tempPath, EncryptedSettingsPath, overwrite: true);

                if (File.Exists(LegacyPlainPath))
                {
                    try { File.Delete(LegacyPlainPath); } catch { }
                }
            }
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static byte[]? ProtectBytes(byte[] plain) => InvokeDpapi(plain, DpapiEntropy, protect: true);

    private static byte[]? UnprotectBytes(byte[] cipher) => InvokeDpapi(cipher, DpapiEntropy, protect: false);

    public static byte[]? ProtectWithEntropy(byte[] plain, byte[] entropy) =>
        InvokeDpapi(plain, entropy, protect: true);

    public static byte[]? UnprotectWithEntropy(byte[] cipher, byte[] entropy) =>
        InvokeDpapi(cipher, entropy, protect: false);

    private static byte[]? InvokeDpapi(byte[] input, byte[] entropy, bool protect)
    {
        if (input.Length == 0) return null;

        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var outBlob = default(DataBlob);

        try
        {
            var inBlob = new DataBlob { cbData = input.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { cbData = entropy.Length, pbData = entHandle.AddrOfPinnedObject() };

            bool ok = protect
                ? CryptProtectData(ref inBlob, "AudioSwitchConfig", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);

            if (!ok || outBlob.pbData == IntPtr.Zero || outBlob.cbData <= 0)
            {
                return null;
            }

            byte[] output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            return output;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero)
            {
                LocalFree(outBlob.pbData);
            }
            if (entHandle.IsAllocated) entHandle.Free();
            if (inHandle.IsAllocated) inHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
