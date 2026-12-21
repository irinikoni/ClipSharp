using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Steam;

public sealed class SecretPayload
{
    public string? SteamUsername { get; set; }
    public string? SteamRefreshToken { get; set; }
    public string? MatchAuthCode { get; set; }
    public string? SteamWebApiKey { get; set; }
    public string? DiscordWebhookUrl { get; set; }
    public string? GsiAuthToken { get; set; }
}

/// <summary>
/// DPAPI-encrypted secret storage bound to the current Windows user account.
/// Existing unreadable/corrupt data is an error, never an empty payload: otherwise a later
/// settings save could silently erase the user's only credentials.
/// </summary>
public sealed class SecretStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public SecretStore(string? path = null)
    {
        _path = path ?? Path.Combine(SteamEnvironment.GetAppDataDir(), "secrets.dat");
    }

    public SecretPayload Load()
    {
        lock (_gate) return LoadUnlocked();
    }

    public void Save(SecretPayload payload)
    {
        lock (_gate) SaveUnlocked(payload);
    }

    public void ClearSteamSession()
    {
        // Hold the lock across the whole read-modify-write so a concurrent Save
        // cannot interleave between Load and Save and resurrect cleared secrets.
        lock (_gate)
        {
            var p = LoadUnlocked();
            p.SteamUsername = null;
            p.SteamRefreshToken = null;
            SaveUnlocked(p);
        }
    }

    private SecretPayload LoadUnlocked()
    {
        if (!File.Exists(_path)) return new SecretPayload();
        try
        {
            var enc = File.ReadAllBytes(_path);
            var raw = OperatingSystem.IsWindows()
                ? ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser)
                : enc;
            var json = Encoding.UTF8.GetString(raw);
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.SecretPayload)
                   ?? throw new InvalidDataException("The secrets file contained null instead of a payload.");
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException(
                $"The existing secrets file '{_path}' could not be read or decrypted. Refusing to treat it as empty or overwrite it. " +
                "Restore the file, or move it aside explicitly if you intend to discard the credentials.", ex);
        }
    }

    private void SaveUnlocked(SecretPayload payload)
    {
        // Even if a caller obtained a payload elsewhere, never overwrite an existing file
        // whose current contents cannot be validated. This is the final data-loss guard.
        if (File.Exists(_path))
            _ = LoadUnlocked();

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var raw = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, CoreJsonContext.Default.SecretPayload));
        var enc = OperatingSystem.IsWindows()
            ? ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser)
            : raw;
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, enc);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
