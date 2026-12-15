using System.IO.Compression;
using System.Security.Claims;
using System.Text.Json;
using Iemas.Api.Services;
using Iemas.Application.Agents;
using Iemas.Application.Agents.Dtos;
using Iemas.Application.Common.Interfaces;
using Iemas.Application.Operations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Iemas.Api.Controllers;

/// <summary>
/// One-click Agent installer. An administrator downloads ONE file, IemasAgent.exe with the setup (server address and
/// a new installer key) attached to its end. Run on a PC it installs itself, removes any earlier IEMAS Agent, starts,
/// and registers with the key so the PC is approved straight away. The older zip (exe + Install-IEMAS-Agent.bat) is
/// still offered for PCs that cannot run a downloaded exe directly.
/// </summary>
[ApiController]
[Route("api/v1/agent-installers")]
[Authorize(Policy = "RequireAdministrator")]
public class AgentInstallersController : ControllerBase
{
    private const string SetupFileName = "iemas-agent-setup.json";

    private readonly AgentInstallKeyService _keys;
    private readonly IConfiguration _configuration;
    private readonly AgentReleaseLocator _release;
    private readonly IAppDbContext _db;
    private readonly InstallerDownloadStore _downloads;

    public AgentInstallersController(AgentInstallKeyService keys, IConfiguration configuration, AgentReleaseLocator release, IAppDbContext db,
        InstallerDownloadStore downloads)
    {
        _keys = keys;
        _configuration = configuration;
        _release = release;
        _db = db;
        _downloads = downloads;
    }

    /// <summary>Whether packages can be built here (the Agent files are mounted into the API container).</summary>
    [HttpGet("availability")]
    public ActionResult<object> Availability() => _release.Folder() is null
        ? Ok(new { available = false, message = "The Agent files are not on the server. Mount windows-client/agent-release at /app/agent-release (see docker-compose.yml)." })
        : Ok(new { available = true, message = (string?)null });

    /// <summary>The published Agent version, whether PCs update themselves, and how many PCs run which version.</summary>
    [HttpGet("release")]
    public async Task<ActionResult<AgentReleaseStatusDto>> Release(CancellationToken cancellationToken)
    {
        var current = _release.Current();
        var versions = await _db.Agents.AsNoTracking()
            .Where(a => a.RegistrationStatus == Iemas.Domain.Agents.AgentRegistrationStatus.Approved)
            .GroupBy(a => a.AgentVersion ?? "unknown")
            .Select(g => new AgentVersionCountDto(g.Key, g.Count()))
            .ToListAsync(cancellationToken);
        var autoUpdate = await SystemSettingsService.GetBoolAsync(_db, SystemSettingKeys.AgentAutoUpdate, cancellationToken);
        var outdated = current is null ? 0 : versions.Where(v => v.Version != current.Version).Sum(v => v.Count);
        return Ok(new AgentReleaseStatusDto(current?.Version, current?.SizeBytes, autoUpdate, outdated,
            versions.OrderByDescending(v => v.Count).ToList(),
            current is null && _release.Folder() is not null
                ? "The release has no version.txt, so PCs cannot update themselves. Publish with windows-client/Publish-Agent.ps1."
                : null));
    }

    /// <summary>
    /// "Update PCs now": asks every PC with a live connection to look for the published Agent straight away instead of
    /// waiting for its 30-minute check. A PC on an Agent from before this existed ignores the request and updates on its
    /// normal check. Only a hint: the Agent still compares versions itself and only updates when the published one is higher.
    /// </summary>
    [HttpPost("update-now")]
    public async Task<ActionResult<object>> UpdateNow(
        [FromServices] Microsoft.AspNetCore.SignalR.IHubContext<Iemas.Api.Hubs.AgentHub> hub,
        [FromServices] Iemas.Api.Realtime.AgentConnectionTracker connections,
        CancellationToken cancellationToken)
    {
        var autoUpdate = await SystemSettingsService.GetBoolAsync(_db, SystemSettingKeys.AgentAutoUpdate, cancellationToken);
        if (!autoUpdate)
            return BadRequest(new { message = "Automatic updates are switched off. Turn on \"Update the Agent on PCs automatically\" under Settings → PC setup first." });
        if (_release.Current() is null)
            return BadRequest(new { message = "No Agent is published on the server (no version.txt). Publish one with windows-client/Publish-Agent.ps1." });

        var agentIds = (await _db.Agents.AsNoTracking()
                .Where(a => a.RegistrationStatus == Iemas.Domain.Agents.AgentRegistrationStatus.Approved)
                .Select(a => a.Id)
                .ToListAsync(cancellationToken))
            .Where(connections.IsConnected)
            .ToList();

        var payload = new { type = "CHECK_UPDATE", serverTimeUtc = DateTimeOffset.UtcNow };
        var sent = 0;
        foreach (var id in agentIds)
        {
            try
            {
                await hub.Clients.User(id.ToString()).SendAsync("AgentCommand", payload, cancellationToken);
                sent++;
            }
            catch (Exception)
            {
                // Best effort: that PC still updates on its own 30-minute check.
            }
        }
        return Ok(new { sent });
    }

    [HttpGet("keys")]
    public async Task<ActionResult<List<AgentInstallKeyDto>>> GetKeys(CancellationToken cancellationToken) =>
        Ok(await _keys.ListAsync(cancellationToken));

    [HttpPost("keys/{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        var result = await _keys.RevokeAsync(id, cancellationToken);
        return result.Succeeded ? NoContent() : BadRequest(new { message = result.Error });
    }

    /// <summary>Creates a new installer key and returns the one-file installer: the Agent exe with its setup attached.</summary>
    [HttpPost("package-exe")]
    public async Task<IActionResult> CreateExePackage([FromBody] CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var built = await BuildExeAsync(request, cancellationToken);
        if (built.Error is not null) return BadRequest(new { message = built.Error });
        using (built.Content) return File(built.Content!.ToArray(), "application/octet-stream", built.FileName!);
    }

    /// <summary>
    /// Same installer as <c>package-exe</c>, but returned as a short-lived link the browser downloads natively. Works in every
    /// browser and needs no ~75 MB in page memory, unlike fetching the file from a script.
    /// </summary>
    [HttpPost("package-exe/prepare")]
    public async Task<IActionResult> PrepareExePackage([FromBody] CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var built = await BuildExeAsync(request, cancellationToken);
        if (built.Error is not null) return BadRequest(new { message = built.Error });

        using (built.Content)
        {
            var token = _downloads.Put(built.Content!, built.FileName!, DateTimeOffset.UtcNow);
            return Ok(new { url = $"/api/v1/agent-installers/download/{token}", fileName = built.FileName });
        }
    }

    /// <summary>Zip form of <c>package/prepare</c>: the same zip as <c>package</c>, returned as a short-lived link.</summary>
    [HttpPost("package/prepare")]
    public async Task<IActionResult> PrepareZipPackage([FromBody] CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var built = await BuildZipAsync(request, cancellationToken);
        if (built.Error is not null) return BadRequest(new { message = built.Error });

        using (built.Content)
        {
            var token = _downloads.Put(built.Content!, built.FileName!, DateTimeOffset.UtcNow);
            return Ok(new { url = $"/api/v1/agent-installers/download/{token}", fileName = built.FileName });
        }
    }

    /// <summary>Serves a prepared installer. The unguessable, expiring token in the link is the credential (a plain browser download cannot send a header).</summary>
    [AllowAnonymous]
    [HttpGet("download/{token}")]
    public IActionResult DownloadPrepared(string token)
    {
        var opened = _downloads.Open(token, DateTimeOffset.UtcNow);
        if (opened is null) return NotFound(new { message = "This download link has expired. Click the installer button again." });
        return File(opened.Value.Stream, "application/octet-stream", opened.Value.FileName, enableRangeProcessing: true);
    }

    private sealed record BuiltPackage(MemoryStream? Content, string? FileName, string? Error);

    private async Task<BuiltPackage> BuildExeAsync(CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var folder = _release.Folder();
        if (folder is null) return new BuiltPackage(null, null, NoFilesMessage);

        var created = await CreateKeyAsync(request, cancellationToken);
        if (created.Error is not null) return new BuiltPackage(null, null, created.Error);

        var buffer = new MemoryStream();
        await using (var exe = new FileStream(Path.Combine(folder, "IemasAgent.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await exe.CopyToAsync(buffer, cancellationToken);
        AgentSetupTrailer.Append(buffer, JsonSerializer.Serialize(created.Setup));

        var who = created.WhoName is { } w ? $"-{w}" : "";
        buffer.Position = 0;
        return new BuiltPackage(buffer, $"IEMAS-Agent-Setup{who}-v{_release.Current()?.Version ?? "unknown"}.exe", null);
    }

    /// <summary>Creates a new installer key and returns the zip that carries it (exe, install scripts and setup file).</summary>
    [HttpPost("package")]
    public async Task<IActionResult> CreatePackage([FromBody] CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var built = await BuildZipAsync(request, cancellationToken);
        if (built.Error is not null) return BadRequest(new { message = built.Error });
        using (built.Content) return File(built.Content!.ToArray(), "application/zip", built.FileName!);
    }

    private async Task<BuiltPackage> BuildZipAsync(CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var folder = _release.Folder();
        if (folder is null) return new BuiltPackage(null, null, NoFilesMessage);

        var created = await CreateKeyAsync(request, cancellationToken);
        if (created.Error is not null) return new BuiltPackage(null, null, created.Error);

        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(Path.Combine(folder, "IemasAgent.exe"), "IemasAgent.exe", CompressionLevel.NoCompression);
            foreach (var file in Directory.GetFiles(Path.Combine(folder, "installer")))
            {
                zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
            }

            var entry = zip.CreateEntry(SetupFileName, CompressionLevel.Optimal);
            await using var stream = entry.Open();
            await JsonSerializer.SerializeAsync(stream, created.Setup, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
        }

        var who = created.WhoName ?? "company";
        buffer.Position = 0;
        return new BuiltPackage(buffer, $"IEMAS-Agent-Installer-{who}-v{_release.Current()?.Version ?? "unknown"}-{DateTime.UtcNow:yyyyMMdd}.zip", null);
    }

    private const string NoFilesMessage = "The Agent files are not on the server, so no installer can be built. Mount windows-client/agent-release at /app/agent-release (see docker-compose.yml).";

    private sealed record CreatedKey(object? Setup, string? WhoName, string? Error);

    /// <summary>True for an address that only means "this PC" (localhost, 127.x, ::1), which no other PC can use.</summary>
    public static bool IsLoopback(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u)) return false;
        var host = u.Host.Trim('[', ']');
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(host, out var ip) && (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any)));
    }

    /// <summary>
    /// The address the installed PCs will use. When the CMS page was opened as "localhost" the browser's address is useless to
    /// every other PC, so the server's configured CMS web address (System settings) is used instead. Anything else is kept.
    /// </summary>
    private async Task<(CreateInstallPackageRequest Request, string? Error)> ResolveServerAddressAsync(CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        if (!IsLoopback(request.ServerUrl)) return (request, null);

        var configured = (await SystemSettingsService.GetValueAsync(_db, SystemSettingKeys.CmsBaseUrl, cancellationToken))?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(configured) || IsLoopback(configured)
            || !Uri.TryCreate(configured, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (request, "This page is open as \"localhost\", which only works on this PC. Set the \"CMS web address\" under System > Settings to the server's network address "
                + "(for example http://172.16.2.68:8191), or open the CMS with that address, then try again.");
        }

        return (request with { ServerUrl = configured, AllowSelfSignedCertificate = uri.Scheme == Uri.UriSchemeHttps }, null);
    }

    private async Task<CreatedKey> CreateKeyAsync(CreateInstallPackageRequest request, CancellationToken cancellationToken)
    {
        var resolved = await ResolveServerAddressAsync(request, cancellationToken);
        if (resolved.Error is not null) return new CreatedKey(null, null, resolved.Error);
        request = resolved.Request;

        var userId = Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var created = await _keys.CreateAsync(request, userId, cancellationToken);
        if (!created.Succeeded) return new CreatedKey(null, null, created.Error);

        var setup = new
        {
            serverUrl = request.ServerUrl.Trim().TrimEnd('/'),
            allowSelfSignedCertificate = request.AllowSelfSignedCertificate,
            selfEnrollment = request.SelfEnrollment,
            serverCertificateThumbprint = _configuration["AgentInstaller:CertificateThumbprint"],
            emailAddress = created.Value!.Key.EmailAddress,
            employeeName = created.Value.OwnerName,
            installKey = created.Value.RawKey,
            expiresAt = created.Value.Key.ExpiresAt,
        };
        var who = created.Value.Key.EmailAddress is { } e ? e.Split('@')[0] : null;
        return new CreatedKey(setup, who, null);
    }
}

public record AgentVersionCountDto(string Version, int Count);

public record AgentReleaseStatusDto(string? Version, long? SizeBytes, bool AutoUpdate, int PcsOnOlderVersion, List<AgentVersionCountDto> Versions, string? Problem);
