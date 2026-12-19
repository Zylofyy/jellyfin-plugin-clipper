using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Clipper.Chapters;
using Jellyfin.Plugin.Clipper.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Trickplay;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Clipper.Api;

/// <summary>
/// Chapters (named, non-overlapping regions of a video's timeline) and what the player is showing.
/// Everyone who can watch an item can read its chapters; changing them needs <see cref="ClipperClaims.CanEditChapters"/>.
/// </summary>
[ApiController]
[Route("Clipper")]
[Authorize]
public class ChaptersController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ITrickplayManager _trickplayManager;
    private readonly ChapterStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChaptersController"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="userManager">User manager.</param>
    /// <param name="sessionManager">Session manager.</param>
    /// <param name="mediaSourceManager">Media source manager.</param>
    /// <param name="trickplayManager">Trickplay manager.</param>
    /// <param name="store">Chapter store.</param>
    public ChaptersController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        IMediaSourceManager mediaSourceManager,
        ITrickplayManager trickplayManager,
        ChapterStore store)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _mediaSourceManager = mediaSourceManager;
        _trickplayManager = trickplayManager;
        _store = store;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Gets what the calling device is playing, with its chapters, trickplay tiles and the user's permissions.
    /// </summary>
    /// <returns>The playing item, or 404 when nothing is playing (yet).</returns>
    [HttpGet("NowPlaying")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<NowPlayingDto>> GetNowPlaying()
    {
        var user = GetUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var deviceId = User.FindFirst(ClipperClaims.DeviceId)?.Value;
        var session = _sessionManager.Sessions
            .Where(s => s.UserId.Equals(user.Id) && s.NowPlayingItem is not null && string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastActivityDate)
            .FirstOrDefault();

        var item = session?.NowPlayingItem is null ? null : _libraryManager.GetItemById(session.NowPlayingItem.Id);
        if (item is not Video || !item.IsVisibleStandalone(user))
        {
            return NotFound("Nothing is playing on this device.");
        }

        var mediaSourceId = session!.PlayState?.MediaSourceId;
        var source = _mediaSourceManager.GetStaticMediaSources(item, false, user)
            .FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
        var runTimeTicks = source?.RunTimeTicks ?? item.RunTimeTicks ?? 0;

        return new NowPlayingDto
        {
            ItemId = item.Id,
            MediaSourceId = source?.Id ?? mediaSourceId,
            DurationSeconds = runTimeTicks / (double)TimeSpan.TicksPerSecond,
            CanClip = ClipperClaims.CanClip(User, Config),
            CanEditChapters = ClipperClaims.CanEditChapters(User, Config),
            Chapters = ToDtos(_store.Get(item.Id)),
            Trickplay = await GetTrickplayAsync(_trickplayManager, source?.Id ?? mediaSourceId ?? item.Id.ToString("N")).ConfigureAwait(false)
        };
    }

    /// <summary>
    /// Gets a video's chapters.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <returns>The chapters.</returns>
    [HttpGet("Chapters/{itemId}")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ChaptersDto> GetChapters([FromRoute] Guid itemId)
    {
        if (!TryGetItem(itemId, out var item, out var failure))
        {
            return failure;
        }

        return new ChaptersDto
        {
            ItemId = item.Id,
            DurationSeconds = DurationOf(item),
            CanEdit = ClipperClaims.CanEditChapters(User, Config),
            Chapters = ToDtos(_store.Get(item.Id))
        };
    }

    /// <summary>
    /// Adds a chapter.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="request">Name and region.</param>
    /// <returns>The video's chapters after the change.</returns>
    [HttpPost("Chapters/{itemId}")]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ChaptersDto> AddChapter([FromRoute] Guid itemId, [FromBody] ChapterRequestDto request)
    {
        if (!TryGetEditableItem(itemId, out var item, out var failure))
        {
            return failure;
        }

        var chapter = new ClipperChapter { Name = request.Name ?? string.Empty, StartSeconds = request.StartSeconds, EndSeconds = request.EndSeconds };
        return Respond(item, _store.Add(item.Id, chapter, DurationOf(item), out var error), error);
    }

    /// <summary>
    /// Changes a chapter's name and region.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="chapterId">The chapter.</param>
    /// <param name="request">New name and region.</param>
    /// <returns>The video's chapters after the change.</returns>
    [HttpPut("Chapters/{itemId}/{chapterId}")]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ChaptersDto> UpdateChapter([FromRoute] Guid itemId, [FromRoute] Guid chapterId, [FromBody] ChapterRequestDto request)
    {
        if (!TryGetEditableItem(itemId, out var item, out var failure))
        {
            return failure;
        }

        var chapter = new ClipperChapter { Id = chapterId, Name = request.Name ?? string.Empty, StartSeconds = request.StartSeconds, EndSeconds = request.EndSeconds };
        return Respond(item, _store.Update(item.Id, chapter, DurationOf(item), out var error), error);
    }

    /// <summary>
    /// Deletes a chapter.
    /// </summary>
    /// <param name="itemId">The video.</param>
    /// <param name="chapterId">The chapter.</param>
    /// <returns>The video's chapters after the change.</returns>
    [HttpDelete("Chapters/{itemId}/{chapterId}")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ChaptersDto> DeleteChapter([FromRoute] Guid itemId, [FromRoute] Guid chapterId)
    {
        if (!TryGetEditableItem(itemId, out var item, out var failure))
        {
            return failure;
        }

        return _store.Delete(item.Id, chapterId)
            ? Respond(item, ChapterChangeResult.Saved, string.Empty)
            : NotFound("Chapter not found.");
    }

    /// <summary>
    /// Picks the trickplay resolution best suited for scrub previews (close to 320 pixels wide).
    /// </summary>
    /// <param name="trickplayManager">Trickplay manager.</param>
    /// <param name="mediaSourceId">The media source.</param>
    /// <returns>The trickplay info, or null when there is none.</returns>
    internal static async Task<TrickplayDto?> GetTrickplayAsync(ITrickplayManager trickplayManager, string? mediaSourceId)
    {
        if (!Guid.TryParse(mediaSourceId, out var id))
        {
            return null;
        }

        Dictionary<int, TrickplayInfo> resolutions;
        try
        {
            resolutions = await trickplayManager.GetTrickplayResolutions(id).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }

        var best = resolutions.Values
            .OrderBy(r => r.Width >= 240 ? Math.Abs(r.Width - 320) : 10000 - r.Width)
            .FirstOrDefault();

        return best is null || best.Interval <= 0 || best.TileWidth <= 0 || best.TileHeight <= 0
            ? null
            : new TrickplayDto
            {
                Width = best.Width,
                Height = best.Height,
                TileWidth = best.TileWidth,
                TileHeight = best.TileHeight,
                ThumbnailCount = best.ThumbnailCount,
                Interval = best.Interval
            };
    }

    internal static IReadOnlyList<ChapterDto> ToDtos(IEnumerable<ClipperChapter> chapters)
        => chapters.Select(c => new ChapterDto { Id = c.Id, Name = c.Name, StartSeconds = c.StartSeconds, EndSeconds = c.EndSeconds }).ToList();

    private static double DurationOf(BaseItem item) => (item.RunTimeTicks ?? 0) / (double)TimeSpan.TicksPerSecond;

    private ActionResult<ChaptersDto> Respond(BaseItem item, ChapterChangeResult result, string error) => result switch
    {
        ChapterChangeResult.Saved => new ChaptersDto
        {
            ItemId = item.Id,
            DurationSeconds = DurationOf(item),
            CanEdit = true,
            Chapters = ToDtos(_store.Get(item.Id))
        },
        ChapterChangeResult.NotFound => NotFound(error),
        _ => BadRequest(error)
    };

    private User? GetUser()
    {
        var userId = ClipperClaims.UserId(User);
        return userId.Equals(Guid.Empty) ? null : _userManager.GetUserById(userId);
    }

    private bool TryGetItem(Guid itemId, out BaseItem item, out ActionResult failure)
    {
        item = null!;
        failure = null!;

        var user = GetUser();
        if (user is null)
        {
            failure = Unauthorized();
            return false;
        }

        var found = itemId.Equals(Guid.Empty) ? null : _libraryManager.GetItemById(itemId);
        if (found is not Video || !found.IsVisibleStandalone(user))
        {
            failure = NotFound("Item not found.");
            return false;
        }

        item = found;
        return true;
    }

    private bool TryGetEditableItem(Guid itemId, out BaseItem item, out ActionResult failure)
    {
        if (!TryGetItem(itemId, out item, out failure))
        {
            return false;
        }

        if (!ClipperClaims.CanEditChapters(User, Config))
        {
            failure = StatusCode(StatusCodes.Status403Forbidden, "Editing chapters is limited to administrators.");
            return false;
        }

        return true;
    }
}

/// <summary>
/// Reads Jellyfin's authentication claims.
/// </summary>
internal static class ClipperClaims
{
    /// <summary>The device id claim.</summary>
    public const string DeviceId = "Jellyfin-DeviceId";

    private const string UserIdClaim = "Jellyfin-UserId";
    private const string AdministratorRole = "Administrator";

    public static Guid UserId(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst(UserIdClaim)?.Value, out var id) ? id : Guid.Empty;

    public static bool IsAdmin(ClaimsPrincipal user) => user.IsInRole(AdministratorRole);

    public static bool CanClip(ClaimsPrincipal user, PluginConfiguration config)
        => !UserId(user).Equals(Guid.Empty) && (IsAdmin(user) || config.AllowNonAdminUsers);

    public static bool CanEditChapters(ClaimsPrincipal user, PluginConfiguration config)
        => !UserId(user).Equals(Guid.Empty) && (IsAdmin(user) || config.AllowNonAdminChapterEditing);
}
