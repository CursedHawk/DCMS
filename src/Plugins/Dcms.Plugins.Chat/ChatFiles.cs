using Dcms.Shared.Data;
using Dcms.Shared.Data.Community;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dcms.Plugins.Chat;

/// <summary>
/// Files posted to channels (ADR 0038): uploaded first, then claimed by the message that carries
/// them. Stored in the media bucket under the environment's prefix, which tenant and environment
/// deletion already sweep. The type is sniffed, never the client's word: images, PDF and plain
/// text only. Served to readers of the channel only, with <c>nosniff</c>; anything but an image
/// as a download.
/// </summary>
public static class ChatFiles
{
    public const int MaxPerMessage = 10;
    private const int HeaderBytes = 512;

    /// <summary>The largest file any chat may allow, and room for the form around it.</summary>
    public const long MaxRequestBytes = (ChatSettings.AttachmentCeilingMb + 1) * 1024L * 1024L;

    public static string KeyOf(ChatApp app, Guid attachmentId) =>
        $"tenants/{app.TenantId}/environments/{app.EnvironmentId}/chat/{attachmentId:N}";

    /// <summary>The real type from the leading bytes, or null for anything the chat does not take.</summary>
    public static string? Sniff(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) return "image/gif";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (head.StartsWith("%PDF-"u8)) return "application/pdf";
        // Plain text: valid UTF-8 without NUL or other binary control bytes. Never served as HTML.
        if (head.IndexOf((byte)0) >= 0 || head.ToArray().Any(b => b < 0x09 || b is > 0x0D and < 0x20))
        {
            return null;
        }
        return IsUtf8(head) ? "text/plain; charset=utf-8" : null;
    }

    private static bool IsUtf8(ReadOnlySpan<byte> head)
    {
        // The window may cut a character in two: drop an incomplete sequence at its end.
        var end = head.Length;
        for (var back = 1; back <= 3 && end - back >= 0; back++)
        {
            var b = head[end - back];
            if ((b & 0xC0) == 0x80) continue;
            var need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
            if (need > back) end -= back;
            break;
        }
        return System.Text.Unicode.Utf8.IsValid(head[..end]);
    }

    private static async Task<IFormFile> FileOfAsync(HttpRequest request, ChatProblem tooLarge, CancellationToken ct)
    {
        try
        {
            if (request.HasFormContentType && (await request.ReadFormAsync(ct)).Files.GetFile("file") is { } file) return file;
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw tooLarge;
        }
        catch (InvalidDataException)
        {
            // A form that cannot be read carries no file.
        }
        throw new ChatProblem(400, "Send the file as the form field \"file\".");
    }

    public static async Task<AttachmentDto> UploadAsync(ChatFlow flow, Guid channelId, HttpRequest request, CancellationToken ct)
    {
        var app = flow.App;
        if (!app.Settings.Attachments)
        {
            throw new ChatProblem(400, "Files are off in this chat.");
        }
        var access = await flow.ReadableAsync(channelId, ct);
        flow.EnsureCanWrite(access, posting: true);
        if (flow.Caller.IsGuest)
        {
            throw new ChatProblem(403, "Sign in to share files.");
        }
        var me = flow.Caller.Me!;
        var max = app.Settings.MaxAttachmentMb * 1024L * 1024L;
        var tooLarge = new ChatProblem(413, $"A file has at most {app.Settings.MaxAttachmentMb} MB.");
        // Received only now that the caller may share one.
        var file = await FileOfAsync(request, tooLarge, ct);
        if (file.Length <= 0 || file.Length > max)
        {
            throw tooLarge;
        }
        ChatLimits.Admit($"upload:{me.Id:N}", TimeSpan.FromHours(1), 60, "You have shared many files; try again later.");

        var head = new byte[Math.Min(HeaderBytes, file.Length)];
        await using (var peek = file.OpenReadStream())
        {
            await peek.ReadExactlyAsync(head, ct);
        }
        var type = Sniff(head) ?? throw new ChatProblem(415, "The chat takes images, PDFs and text files.");

        var services = flow.Services;
        var db = flow.Db;
        await SweepOrphansAsync(flow, me.Id, ct);
        async Task<bool> FitsAsync() =>
            await WorkspaceStorage.UsedAsync(services.GetRequiredService<MediaDbContext>(), db, app.TenantId, ct) + file.Length <= await QuotaAsync(services, app, ct);
        var full = new ChatProblem(507, "This site has used all of its storage.");
        if (!await FitsAsync())
        {
            throw full;
        }

        var attachment = new CommunityAttachment
        {
            Id = Guid.NewGuid(), TenantId = app.TenantId, EnvironmentId = app.EnvironmentId,
            ChannelId = access.Channel.Id, UploaderId = me.Id,
            FileName = SafeName(file.FileName, type), ContentType = type, Size = file.Length,
        };
        attachment.StorageKey = KeyOf(app, attachment.Id);
        await using var body = file.OpenReadStream();
        var storage = services.GetRequiredService<IObjectStorage>();
        try
        {
            await storage.PutAsync(Bucket(services), attachment.StorageKey, body, file.Length, type, ct);
            await using var recording = await WorkspaceStorage.BeginRecordingAsync(db.Database, app.TenantId, ct);
            // Again, now that no other upload can record: another may have taken the space meanwhile.
            if (!await FitsAsync())
            {
                throw full;
            }
            db.Attachments.Add(attachment);
            await db.SaveChangesAsync(ct);
            await recording.CommitAsync(ct);
        }
        catch
        {
            // Refused, failed or canceled: a file without its row would count against nobody's storage.
            try
            {
                if (!await db.Attachments.In(app).AnyAsync(a => a.Id == attachment.Id, CancellationToken.None))
                {
                    await storage.DeleteAsync(Bucket(services), attachment.StorageKey, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ChatFiles))
                    .LogWarning(ex, "Deleting unrecorded chat file {Key} failed.", attachment.StorageKey);
            }
            throw;
        }
        return ChatDtos.Attachment(app, attachment);
    }

    /// <summary>The caller's own unsent uploads to this channel, for the message that carries them.</summary>
    internal static async Task<List<CommunityAttachment>> ClaimAsync(ChatFlow flow, Guid channelId, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (!flow.App.Settings.Attachments)
        {
            throw new ChatProblem(400, "Files are off in this chat.");
        }
        var wanted = ids.Distinct().ToList();
        if (wanted.Count > MaxPerMessage)
        {
            throw new ChatProblem(400, $"A message carries at most {MaxPerMessage} files.");
        }
        var me = flow.Caller.Me!.Id;
        var files = await flow.Db.Attachments.In(flow.App)
            .Where(a => wanted.Contains(a.Id) && a.ChannelId == channelId && a.UploaderId == me && a.MessageId == null)
            .ToListAsync(ct);
        if (files.Count != wanted.Count)
        {
            throw new ChatProblem(400, "A file is missing: upload it again.");
        }
        return files;
    }

    /// <summary>A removed message's files: the objects and their rows.</summary>
    internal static async Task DiscardAsync(ChatFlow flow, Guid messageId, CancellationToken ct)
    {
        var files = await flow.Db.Attachments.In(flow.App).Where(a => a.MessageId == messageId).ToListAsync(ct);
        await DeleteAsync(flow, files, ct);
    }

    private static async Task DeleteAsync(ChatFlow flow, List<CommunityAttachment> files, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return;
        }
        var storage = flow.Services.GetRequiredService<IObjectStorage>();
        var bucket = Bucket(flow.Services);
        foreach (var file in files)
        {
            try
            {
                await storage.DeleteAsync(bucket, file.StorageKey, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The row goes regardless; tenant and environment deletion sweep the prefix.
                flow.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ChatFiles))
                    .LogWarning(ex, "Deleting chat file {Key} failed.", file.StorageKey);
            }
        }
        flow.Db.Attachments.RemoveRange(files);
        await flow.Db.SaveChangesAsync(ct);
    }

    /// <summary>Uploads never sent within a day are dropped, the next time their uploader uploads.</summary>
    private static async Task SweepOrphansAsync(ChatFlow flow, Guid uploaderId, CancellationToken ct)
    {
        var stale = DateTimeOffset.UtcNow.AddDays(-1);
        var orphans = await flow.Db.Attachments.In(flow.App)
            .Where(a => a.UploaderId == uploaderId && a.MessageId == null && a.CreatedAt < stale)
            .Take(50).ToListAsync(ct);
        await DeleteAsync(flow, orphans, ct);
    }

    /// <summary>Streams a file to a reader of its channel.</summary>
    public static async Task<IResult> ServeAsync(ChatFlow flow, Guid attachmentId, HttpContext http, CancellationToken ct)
    {
        var file = await flow.Db.Attachments.In(flow.App).AsNoTracking().FirstOrDefaultAsync(a => a.Id == attachmentId, ct)
                   ?? throw ChatProblem.NotFound();
        await flow.ReadableAsync(file.ChannelId, ct);
        if (file.MessageId is null && file.UploaderId != flow.Caller.Me?.Id)
        {
            throw ChatProblem.NotFound();
        }
        var read = await flow.Services.GetRequiredService<IObjectStorage>().OpenReadAsync(Bucket(flow.Services), file.StorageKey, ct: ct)
                   ?? throw ChatProblem.NotFound();
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "private, max-age=3600";
        headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        var image = file.ContentType.StartsWith("image/", StringComparison.Ordinal);
        headers.ContentDisposition = new System.Net.Mime.ContentDisposition
        {
            Inline = image,
            FileName = file.FileName,
        }.ToString();
        http.Response.RegisterForDisposeAsync(read);
        return Results.Stream(read.Body, file.ContentType);
    }

    private static string SafeName(string? raw, string type)
    {
        var name = Path.GetFileName(raw ?? "").Trim();
        name = new string(name.Where(ch => !char.IsControl(ch) && ch is not ('"' or '\\' or '/')).ToArray());
        if (name.Length == 0)
        {
            name = "file" + type switch
            {
                "image/jpeg" => ".jpg",
                "image/png" => ".png",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                "application/pdf" => ".pdf",
                _ => ".txt",
            };
        }
        return name.Length > 200 ? name[^200..] : name;
    }

    private static string Bucket(IServiceProvider services) => services.GetRequiredService<IOptions<StorageOptions>>().Value.MediaBucket;

    private static async Task<long> QuotaAsync(IServiceProvider services, ChatApp app, CancellationToken ct) =>
        await services.GetRequiredService<TenancyDbContext>().Tenants.IgnoreTenantFilter()
            .Where(t => t.Id == app.TenantId.ToString())
            .Select(t => (long?)t.StorageQuotaBytes)
            .FirstOrDefaultAsync(ct) ?? Tenant.DefaultStorageQuotaBytes;
}
