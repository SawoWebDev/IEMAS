using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Iemas.Api.Services;

/// <summary>
/// Holds a freshly built installer for a few minutes behind an unguessable link, so the browser can save it with a normal
/// download instead of the CMS pulling ~75 MB through a script (which Chrome cut off partway). The link is created by an
/// administrator's authenticated request; the token (256 random bits) is the only thing needed to fetch it, and it expires.
/// </summary>
public sealed class InstallerDownloadStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private sealed record Entry(string Path, string FileName, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "iemas-installers");

    /// <summary>Saves the installer and returns the token that downloads it.</summary>
    public string Put(MemoryStream content, string fileName, DateTimeOffset now)
    {
        Sweep(now);
        Directory.CreateDirectory(_folder);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var path = Path.Combine(_folder, token + ".bin");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            content.Position = 0;
            content.CopyTo(file);
        }
        _entries[token] = new Entry(path, fileName, now + Lifetime);
        return token;
    }

    /// <summary>Opens the installer for a valid, unexpired token (it may be opened again, e.g. when a browser resumes a download).</summary>
    public (FileStream Stream, string FileName)? Open(string token, DateTimeOffset now)
    {
        Sweep(now);
        if (!_entries.TryGetValue(token, out var entry) || entry.ExpiresAt <= now) return null;
        try
        {
            return (new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read), entry.FileName);
        }
        catch (IOException) { return null; }
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (token, entry) in _entries)
        {
            if (entry.ExpiresAt > now) continue;
            if (!_entries.TryRemove(token, out _)) continue;
            try { File.Delete(entry.Path); } catch { /* still being read; removed with the temp folder later */ }
        }
    }
}
