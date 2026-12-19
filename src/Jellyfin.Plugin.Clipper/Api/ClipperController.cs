using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Clipper.Chapters;
using Jellyfin.Plugin.Clipper.Clipping;
using Jellyfin.Plugin.Clipper.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Api;

/// <summary>
/// The Clipper API.
/// </summary>
[ApiController]
[Route("Clipper")]
[Authorize]
public class ClipperController : ControllerBase
{
    private const string AdministratorRole = "Administrator";
    private const string UserIdClaim = "Jellyfin-UserId";
    private const string DeviceIdClaim = "Jellyfin-DeviceId";
    private const double MaxPreviewSeconds = 300;

    private static readonly CollectionTypeOptions?[] _eligibleLibraryTypes =
        [null, CollectionTypeOptions.movies, CollectionTypeOptions.homevideos, CollectionTypeOptions.musicvideos, CollectionTypeOptions.mixed];

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ClipJobManager _jobs;
    private readonly FfmpegRunner _ffmpeg;
    private readonly ChapterStore _chapters;
    private readonly PreviewCache _previews;
    private readonly ITrickplayManager _trickplayManager;
    private readonly ILogger<ClipperController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClipperController"/> class.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="userManager">User manager.</param>
    /// <param name="sessionManager">Session manager.</param>
    /// <param name="mediaSourceManager">Media source manager.</param>
    /// <param name="jobs">Clip job manager.</param>
    /// <param name="ffmpeg">ffmpeg runner.</param>
    /// <param name="chapters">Chapter store.</param>
    /// <param name="previews">Preview cache.</param>
    /// <param name="trickplayManager">Trickplay manager.</param>
    /// <param name="logger">Logger.</param>
    public ClipperController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        IMediaSourceManager mediaSourceManager,
        ClipJobManager jobs,
        FfmpegRunner ffmpeg,
        ChapterStore chapters,
        PreviewCache previews,
        ITrickplayManager trickplayManager,
        ILogger<ClipperController> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _mediaSourceManager = mediaSourceManager;
        _jobs = jobs;
        _ffmpeg = ffmpeg;
        _chapters = chapters;
        _previews = previews;
        _trickplayManager = trickplayManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private bool IsAdmin => User.IsInRole(AdministratorRole);

    /// <summary>
    /// Serves the web client script that adds the clip button to the video player.
    /// </summary>
    /// <returns>The script.</returns>
    [HttpGet("clipper.js")]
    [AllowAnonymous]
    public ActionResult GetClientScript()
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.clipper.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=600";
        return File(stream, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Tells the client whether to show the clip button.
    /// </summary>
    /// <returns>The status.</returns>
    [HttpGet("Status")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ClipperStatusDto> GetStatus()
    {
        return new ClipperStatusDto
        {
            CanClip = GetUserId() != Guid.Empty && (IsAdmin || Config.AllowNonAdminUsers),
            Version = Plugin.Instance?.Version.ToString() ?? string.Empty
        };
    }

    /// <summary>
    /// Gets what is playing on the calling device, plus the libraries a clip can be saved to.
    /// </summary>
    /// <param name="itemId">Optional item id; defaults to the item playing on the calling device.</param>
    /// <param name="mediaSourceId">Optional media source id.</param>
    /// <returns>The clip context.</returns>
    [HttpGet("Context")]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<ClipContextDto>> GetContext([FromQuery] Guid? itemId, [FromQuery] string? mediaSourceId)
    {
        if (!TryGetClipper(out var user, out var failure))
        {
            return failure;
        }

        var deviceId = User.FindFirst(DeviceIdClaim)?.Value;
        var session = _sessionManager.Sessions
            .Where(s => s.UserId.Equals(user.Id) && s.NowPlayingItem is not null && string.Equals(s.DeviceId, deviceId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastActivityDate)
            .FirstOrDefault();

        var resolvedItemId = itemId is { } id && !id.Equals(Guid.Empty) ? id : session?.NowPlayingItem?.Id ?? Guid.Empty;
        if (resolvedItemId.Equals(Guid.Empty))
        {
            return NotFound("Nothing is playing on this device.");
        }

        var sessionMatches = session?.NowPlayingItem is not null && session.NowPlayingItem.Id.Equals(resolvedItemId);
        var playState = sessionMatches ? session!.PlayState : null;
        if (string.IsNullOrEmpty(mediaSourceId))
        {
            mediaSourceId = playState?.MediaSourceId;
        }

        if (!TryResolveSource(user, resolvedItemId, mediaSourceId, out var source, out failure))
        {
            return failure;
        }

        double? position = null;
        if (playState?.PositionTicks is long ticks)
        {
            position = ticks / (double)TimeSpan.TicksPerSecond;
            if (!playState.IsPaused)
            {
                // Clients report progress every few seconds; extrapolate since the last report.
                position += Math.Clamp((DateTime.UtcNow - session!.LastPlaybackCheckIn).TotalSeconds, 0, 15);
            }

            if (source.DurationSeconds > 0)
            {
                position = Math.Min(position.Value, source.DurationSeconds);
            }
        }

        var config = Config;
        var audioTracks = source.Info.MediaStreams?
            .Where(s => s.Type == MediaStreamType.Audio && !s.IsExternal)
            .Select(s => new AudioTrackDto { Index = s.Index, Title = s.DisplayTitle ?? ("Track " + s.Index.ToString(CultureInfo.InvariantCulture)), IsDefault = s.IsDefault })
            .ToList() ?? new List<AudioTrackDto>();

        var playingAudio = playState?.AudioStreamIndex ?? source.Info.DefaultAudioStreamIndex;
        if (playingAudio is not null && audioTracks.All(t => t.Index != playingAudio))
        {
            playingAudio = audioTracks.FirstOrDefault()?.Index;
        }

        return new ClipContextDto
        {
            ItemId = resolvedItemId,
            ItemName = source.DisplayName,
            MediaSourceId = source.Info.Id,
            DurationSeconds = source.DurationSeconds,
            PositionSeconds = position,
            AudioStreamIndex = playingAudio,
            AudioTracks = audioTracks,
            Targets = GetTargets(user).Select(t => t.Dto).ToList(),
            SuggestedTitle = source.DisplayName + " clip",
            IsHdr = source.Hdr != HdrKind.None,
            Chapters = ChaptersController.ToDtos(_chapters.Get(resolvedItemId)),
            Trickplay = await ChaptersController.GetTrickplayAsync(_trickplayManager, source.Info.Id).ConfigureAwait(false),
            Defaults = new ClipDefaultsDto
            {
                LeadSeconds = Math.Max(0, config.DefaultLeadSeconds),
                LengthSeconds = Math.Max(1, config.DefaultClipLengthSeconds),
                MaxLengthSeconds = Math.Max(0, config.MaxClipLengthSeconds),
                Mode = ParseMode(config.DefaultMode) == ClipMode.Copy ? "copy" : "encode"
            }
        };
    }

    /// <summary>
    /// Gets a JPEG of a single frame, used for the start/end previews in the clip dialog.
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="seconds">Position in seconds.</param>
    /// <param name="mediaSourceId">Optional media source id.</param>
    /// <param name="width">Image width.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The image.</returns>
    [HttpGet("Frame")]
    public async Task<ActionResult> GetFrame(
        [FromQuery] Guid itemId,
        [FromQuery] double seconds,
        [FromQuery] string? mediaSourceId,
        [FromQuery] int width = 320,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetEditor(out var user, out var failure) || !TryResolveSource(user, itemId, mediaSourceId, out var source, out failure))
        {
            return failure;
        }

        if (!double.IsFinite(seconds))
        {
            return BadRequest("Invalid position.");
        }

        var position = Math.Max(0, source.DurationSeconds > 0 ? Math.Min(seconds, source.DurationSeconds - 0.05) : seconds);
        var tonemap = Config.TonemapHdr ? source.Hdr : HdrKind.None;

        try
        {
            byte[] bytes;
            try
            {
                bytes = await _ffmpeg.CaptureAsync(FfmpegArguments.Frame(source.Path, position, width, tonemap), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }
            catch (FfmpegException) when (tonemap != HdrKind.None)
            {
                // An ffmpeg without zscale: fall back to an un-tone-mapped frame.
                bytes = await _ffmpeg.CaptureAsync(FfmpegArguments.Frame(source.Path, position, width, HdrKind.None), TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            }

            if (bytes.Length == 0)
            {
                return NotFound("No frame at this position.");
            }

            Response.Headers.CacheControl = "private, max-age=3600";
            return File(bytes, "image/jpeg");
        }
        catch (OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout);
        }
        catch (FfmpegException ex)
        {
            _logger.LogWarning("Clipper could not extract a frame from {Path}: {Error}", source.Path, ex.ErrorOutput);
            return Problem("Could not extract a frame.", statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// Gets a small preview video of a range (at most 5 minutes), as a seekable MP4 so the editors can scrub through it.
    /// Previews are cached for a while, so asking for the same range again is instant.
    /// </summary>
    /// <param name="itemId">Item id.</param>
    /// <param name="startSeconds">Start.</param>
    /// <param name="endSeconds">End.</param>
    /// <param name="mediaSourceId">Optional media source id.</param>
    /// <param name="audioStreamIndex">Optional audio stream index.</param>
    /// <returns>The preview video.</returns>
    [HttpGet("Preview")]
    public async Task<ActionResult> GetPreview(
        [FromQuery] Guid itemId,
        [FromQuery] double startSeconds,
        [FromQuery] double endSeconds,
        [FromQuery] string? mediaSourceId,
        [FromQuery] int? audioStreamIndex)
    {
        if (!TryGetEditor(out var user, out var failure) || !TryResolveSource(user, itemId, mediaSourceId, out var source, out failure))
        {
            return failure;
        }

        if (!TryValidateRange(source, startSeconds, endSeconds, MaxPreviewSeconds, out var start, out var end, out var error))
        {
            return BadRequest(error);
        }

        var audio = ValidateAudio(source, audioStreamIndex);
        var tonemap = Config.TonemapHdr ? source.Hdr : HdrKind.None;

        string? path;
        try
        {
            path = await _previews.GetAsync(source.Path, start, end - start, audio, tonemap, HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new EmptyResult();
        }

        if (path is null)
        {
            return Problem("Could not create the preview.", statusCode: StatusCodes.Status500InternalServerError);
        }

        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, "video/mp4", enableRangeProcessing: true);
    }

    /// <summary>
    /// Starts creating a clip.
    /// </summary>
    /// <param name="request">The clip request.</param>
    /// <returns>The queued job.</returns>
    [HttpPost("Clips")]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ClipJobDto> CreateClip([FromBody] CreateClipRequestDto request)
    {
        if (!TryGetClipper(out var user, out var failure) || !TryResolveSource(user, request.ItemId, request.MediaSourceId, out var source, out failure))
        {
            return failure;
        }

        var config = Config;
        var maxLength = config.MaxClipLengthSeconds > 0 ? config.MaxClipLengthSeconds : double.MaxValue;
        if (!TryValidateRange(source, request.StartSeconds, request.EndSeconds, maxLength, out var start, out var end, out var error))
        {
            return BadRequest(error);
        }

        var target = GetTargets(user).FirstOrDefault(t => string.Equals(t.Dto.Id, request.TargetId, StringComparison.OrdinalIgnoreCase));
        if (target.Dto is null)
        {
            return BadRequest("Pick a library to save the clip to.");
        }

        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length == 0)
        {
            title = source.DisplayName + " clip";
        }

        if (title.Length > 200)
        {
            title = title[..200];
        }

        var job = _jobs.Enqueue(new ClipSpec
        {
            UserId = user.Id,
            ItemId = request.ItemId,
            SourceName = source.DisplayName,
            InputPath = source.Path,
            StartSeconds = start,
            EndSeconds = end,
            Title = title,
            Mode = ParseMode(request.Mode ?? config.DefaultMode),
            AudioStreamIndex = ValidateAudio(source, request.AudioStreamIndex),
            Hdr = source.Hdr,
            LibraryLocation = target.Location,
            LibraryName = target.Dto.LibraryName,
            FolderPerClip = target.FolderPerClip
        });

        return ToDto(job);
    }

    /// <summary>
    /// Gets the calling user's recent clip jobs.
    /// </summary>
    /// <returns>The jobs.</returns>
    [HttpGet("Jobs")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<IReadOnlyList<ClipJobDto>> GetJobs()
    {
        var userId = GetUserId();
        if (userId.Equals(Guid.Empty))
        {
            return Unauthorized();
        }

        return _jobs.GetForUser(userId).Select(ToDto).ToList();
    }

    /// <summary>
    /// Gets a clip job.
    /// </summary>
    /// <param name="id">Job id.</param>
    /// <returns>The job.</returns>
    [HttpGet("Jobs/{id}")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ClipJobDto> GetJob([FromRoute] Guid id)
    {
        var job = _jobs.Get(id);
        if (job is null || !CanSee(job))
        {
            return NotFound();
        }

        return ToDto(job);
    }

    /// <summary>
    /// Cancels a clip job.
    /// </summary>
    /// <param name="id">Job id.</param>
    /// <returns>The job.</returns>
    [HttpDelete("Jobs/{id}")]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<ClipJobDto> CancelJob([FromRoute] Guid id)
    {
        var job = _jobs.Get(id);
        if (job is null || !CanSee(job))
        {
            return NotFound();
        }

        _jobs.Cancel(job);
        return ToDto(job);
    }

    private static ClipMode ParseMode(string? mode)
        => string.Equals(mode, "copy", StringComparison.OrdinalIgnoreCase) ? ClipMode.Copy : ClipMode.Encode;

    private static string DisplayName(BaseItem item)
    {
        if (item is Episode episode && !string.IsNullOrEmpty(episode.SeriesName))
        {
            var number = episode.ParentIndexNumber is int s && episode.IndexNumber is int e
                ? string.Format(CultureInfo.InvariantCulture, " S{0:00}E{1:00}", s, e)
                : string.Empty;
            return episode.SeriesName + number + " - " + episode.Name;
        }

        if (item is Movie && item.ProductionYear is int year && !(item.Name ?? string.Empty).Contains(year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return string.Format(CultureInfo.InvariantCulture, "{0} ({1})", item.Name, year);
        }

        return item.Name ?? "Clip";
    }

    private static int? ValidateAudio(ResolvedSource source, int? requested)
    {
        if (requested == FfmpegArguments.AllAudioTracks)
        {
            return FfmpegArguments.AllAudioTracks;
        }

        // Only embedded audio can be mapped from the source file; anything else falls back to the first track.
        var match = source.Info.MediaStreams?.FirstOrDefault(s => s.Index == requested && s.Type == MediaStreamType.Audio && !s.IsExternal);
        return match?.Index;
    }

    private static bool TryValidateRange(ResolvedSource source, double startSeconds, double endSeconds, double maxLength, out double start, out double end, out string error)
    {
        start = startSeconds;
        end = endSeconds;
        error = string.Empty;

        if (!double.IsFinite(start) || !double.IsFinite(end))
        {
            error = "Invalid clip range.";
            return false;
        }

        start = Math.Max(0, start);
        if (source.DurationSeconds > 0)
        {
            end = Math.Min(end, source.DurationSeconds);
        }

        if (end - start < 0.5)
        {
            error = "The clip must be at least half a second long.";
            return false;
        }

        if (end - start > maxLength + 0.01)
        {
            error = string.Format(CultureInfo.InvariantCulture, "Clips can be at most {0}.", ClipPaths.FormatTimestamp(maxLength));
            return false;
        }

        return true;
    }

    private ClipJobDto ToDto(ClipJob job) => new()
    {
        Id = job.Id,
        State = job.State.ToString(),
        Progress = Math.Round(job.Progress, 4),
        Title = job.Spec.Title,
        LibraryName = job.Spec.LibraryName,
        // ffmpeg errors can mention server paths, which only administrators get to see.
        Error = job.Error is null || IsAdmin ? job.Error : "Creating the clip failed. An administrator can find the details in the server log.",
        FileName = job.OutputPath is null ? null : Path.GetFileName(job.OutputPath),
        OutputPath = IsAdmin ? job.OutputPath : null,
        QueuePosition = job.State == ClipJobState.Queued ? _jobs.QueuePosition(job) : 0,
        CreatedUtc = job.CreatedUtc
    };

    private bool CanSee(ClipJob job) => IsAdmin || job.Spec.UserId.Equals(GetUserId());

    private Guid GetUserId()
        => Guid.TryParse(User.FindFirst(UserIdClaim)?.Value, out var id) ? id : Guid.Empty;

    private bool TryGetClipper(out User user, out ActionResult failure)
    {
        user = null!;
        failure = null!;

        var userId = GetUserId();
        var found = userId.Equals(Guid.Empty) ? null : _userManager.GetUserById(userId);
        if (found is null)
        {
            failure = Unauthorized();
            return false;
        }

        if (!IsAdmin && !Config.AllowNonAdminUsers)
        {
            failure = StatusCode(StatusCodes.Status403Forbidden, "Clip creation is limited to administrators.");
            return false;
        }

        user = found;
        return true;
    }

    /// <summary>
    /// Frames and previews serve both editors: users who may clip or edit chapters.
    /// </summary>
    private bool TryGetEditor(out User user, out ActionResult failure)
    {
        if (ClipperClaims.CanEditChapters(User, Config))
        {
            failure = null!;
            user = _userManager.GetUserById(ClipperClaims.UserId(User))!;
            if (user is null)
            {
                failure = Unauthorized();
                return false;
            }

            return true;
        }

        return TryGetClipper(out user, out failure);
    }

    private bool TryResolveSource(User user, Guid itemId, string? mediaSourceId, out ResolvedSource source, out ActionResult failure)
    {
        source = null!;
        failure = null!;

        var item = itemId.Equals(Guid.Empty) ? null : _libraryManager.GetItemById(itemId);
        if (item is not Video || !item.IsVisibleStandalone(user))
        {
            failure = NotFound("Item not found.");
            return false;
        }

        var sources = _mediaSourceManager.GetStaticMediaSources(item, false, user);
        var info = (string.IsNullOrEmpty(mediaSourceId) ? null : sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase)))
            ?? sources.FirstOrDefault();

        if (info is null || info.Protocol != MediaProtocol.File || string.IsNullOrEmpty(info.Path) || !System.IO.File.Exists(info.Path))
        {
            failure = BadRequest("Only video files stored on the server can be clipped.");
            return false;
        }

        if (info.VideoType is { } videoType && videoType != VideoType.VideoFile)
        {
            failure = BadRequest("DVD/Blu-ray folders and ISO images cannot be clipped.");
            return false;
        }

        var video = info.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
        var runTimeTicks = info.RunTimeTicks ?? item.RunTimeTicks ?? 0;

        source = new ResolvedSource(
            info,
            info.Path,
            DisplayName(item),
            runTimeTicks / (double)TimeSpan.TicksPerSecond,
            GetHdrKind(video));
        return true;
    }

    private static HdrKind GetHdrKind(MediaStream? video)
    {
        if (video is null || !string.Equals(video.VideoRange.ToString(), "HDR", StringComparison.OrdinalIgnoreCase))
        {
            return HdrKind.None;
        }

        var isHlg = string.Equals(video.ColorTransfer, "arib-std-b67", StringComparison.OrdinalIgnoreCase)
            || video.VideoRangeType.ToString().Contains("HLG", StringComparison.OrdinalIgnoreCase);
        return isHlg ? HdrKind.Hlg : HdrKind.Pq;
    }

    private List<(ClipTargetDto Dto, string Location, bool FolderPerClip)> GetTargets(User user)
    {
        var config = Config;
        var allowed = (config.AllowedLibraryIds ?? Array.Empty<string>())
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => !g.Equals(Guid.Empty))
            .ToHashSet();

        var isAdmin = IsAdmin;
        var targets = new List<(ClipTargetDto, string, bool)>();

        foreach (var folder in _libraryManager.GetVirtualFolders().OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!_eligibleLibraryTypes.Contains(folder.CollectionType) || !Guid.TryParse(folder.ItemId, out var libraryId))
            {
                continue;
            }

            if (allowed.Count > 0 && !allowed.Contains(libraryId))
            {
                continue;
            }

            var libraryItem = _libraryManager.GetItemById(libraryId);
            if (libraryItem is null || !libraryItem.IsVisible(user))
            {
                continue;
            }

            var locations = folder.Locations ?? Array.Empty<string>();
            for (var i = 0; i < locations.Length; i++)
            {
                if (!Directory.Exists(locations[i]))
                {
                    continue;
                }

                var label = locations.Length > 1
                    ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", folder.Name, Path.GetFileName(Path.TrimEndingDirectorySeparator(locations[i])))
                    : folder.Name;

                var dto = new ClipTargetDto
                {
                    Id = libraryId.ToString("N", CultureInfo.InvariantCulture) + ":" + i.ToString(CultureInfo.InvariantCulture),
                    LibraryName = folder.Name,
                    CollectionType = folder.CollectionType?.ToString(),
                    Path = isAdmin ? Path.Combine(locations[i], ClipPaths.SanitizeRelativeFolder(config.ClipsFolderName)) : null,
                    Label = label
                };

                targets.Add((dto, locations[i], folder.CollectionType == CollectionTypeOptions.movies));
            }
        }

        return targets;
    }

    private sealed record ResolvedSource(MediaSourceInfo Info, string Path, string DisplayName, double DurationSeconds, HdrKind Hdr);
}
