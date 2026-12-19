# Clipper for Jellyfin

[![Build](https://github.com/Zylofyy/jellyfin-plugin-clipper/actions/workflows/build.yml/badge.svg)](https://github.com/Zylofyy/jellyfin-plugin-clipper/actions/workflows/build.yml)

Cut clips and mark chapters in whatever you are watching, without leaving the player.

- **Clips:** a ✂ **Create clip** button in the Jellyfin web video player opens a dialog that starts around the current
  playback position. Pick the range on a timeline, scrub through it, give the clip a title and a library, and the
  server cuts it with Jellyfin's own ffmpeg and adds it to the library within seconds.
- **Chapters:** mark named regions of a video. The player's seek bar is carved into segments at the chapter
  boundaries, hovering a segment shows the chapter name, and a chapter list lets you jump to, add, edit, delete or clip
  chapters.

![The player with chapters](docs/chapters-hover.png)

![The clip dialog](docs/clip-dialog.png)

## Features

### Clips

- **Clip button in the video player**, next to the settings button. It is only shown to users allowed to clip.
- **Range picker that starts where you are**: by default the clip starts 5 seconds before the current position and
  lasts 30 seconds (both configurable). A zoomable timeline shows the clip, the spot you were watching and the video's
  chapters. Drag the handles or the whole range, nudge by ±1 s or ±0.1 s, use arrow keys on the handles, or type
  `1:02:03.4`.
- **Preview with a scrub bar**: drag along it to see any frame of the range (instantly from Jellyfin's trickplay
  thumbnails when they exist, then as a sharp frame), or press play. Dragging a range handle shows the frame you are
  cutting at.
- **No length limit** by default (administrators can set one).
- **Title** and **library** picker. The list contains the movie, home video, music video and mixed libraries the user
  can access; administrators can narrow it down.
- **Two quality modes**:
  - *Precise*: frame-accurate re-encode to H.264/AAC MP4 (plays everywhere, scaled to 1080p max by default,
    HDR tone-mapped to SDR).
  - *Fast*: stream copy of the original video, audio (and, for MKV, subtitles), near instant and lossless. It
    starts at the keyframe before your start point.
- **Audio track choice**: defaults to the track you were listening to, or keep all tracks.
- **Background jobs** with progress, a queue (one encode at a time by default) and cancel. Close the dialog and you
  get a notification when the clip is done.
- Writes an **.nfo** with the exact title, a plot like *"Clipped from Movie (2010) (1:02:03 - 1:02:33)"* and a `Clip`
  tag, so clips are easy to find and filter.

### Chapters

- **Carved seek bar**: the player's progress bar is split into one segment per chapter, with a small gap at every
  chapter boundary. Parts of the video that are not in a chapter get their own, dimmer, segments.
- **Hover preview**: the segment under the pointer grows, and a popup shows a frame, the chapter name and the time.
- **Chapter chip** next to the play controls shows the chapter you are in (*Ch 2 Bouncing dots*); click it for the
  **chapter list**: thumbnails, times and lengths, *Now playing*, click a chapter to jump to it.
- **Add, edit and delete**: a chapter is a name plus a start and end. The editor has the same timeline and scrub
  preview as the clip dialog, with the other chapters drawn as blocked regions. **Chapters cannot overlap**: handles
  stop at the neighbouring chapters, and typed times that would overlap are refused until fixed. Deleting asks for
  confirmation.
- **Clip a chapter** straight from the list: the clip dialog opens with the chapter's range and name.
- Chapters belong to the video and are shared: everyone who can watch it sees them. Adding, editing and deleting is
  for administrators by default, and can be opened up to all users.

![The carved seek bar, the chapter chip and the clip button](docs/player-controls.png)

### Permissions

Administrators only by default, for both clips and chapter editing. Each can be opened up to all users separately.
Users can only clip or edit items they can watch, only save to libraries they have access to, and never see server
paths.

## Requirements

- Jellyfin **12.x** (built against 12.0 and tested on 12.4).
- The web client, or an app that shows the web client from your server, while using the web video player.
  Native players (e.g. ExoPlayer in the Android app, Swiftfin, Kodi) do not show the button.
- Clips can only be made from video files stored on the server, not from `.strm` or remote items, Live TV, or
  DVD/Blu-ray folders and ISOs.

## Installation

### From the plugin repository

Available once a release has been published (see *Releasing* below).

1. In Jellyfin go to **Dashboard → Plugins → Repositories** (or **Catalog → ⚙**) and add
   `https://raw.githubusercontent.com/Zylofyy/jellyfin-plugin-clipper/main/manifest.json`
2. Install **Clipper** from the catalog and restart Jellyfin.

### Manually

1. Download `clipper_x.y.z.0.zip` from the [releases](https://github.com/Zylofyy/jellyfin-plugin-clipper/releases).
2. Extract it into a `Clipper` folder inside Jellyfin's plugin directory (for example `/config/plugins/Clipper` in
   the official Docker image, `/var/lib/jellyfin/plugins/Clipper` on Debian/Ubuntu,
   `%ProgramData%\Jellyfin\Server\plugins\Clipper` on Windows).
3. Restart Jellyfin.

### Getting the button into the web client

Nothing to do. Clipper adds its script to the web client's page (`index.html`) as Jellyfin serves it, so no files
are changed and it works when Jellyfin cannot write to its web folder, as with the Debian/Ubuntu packages. No other
plugin is needed. After installing or updating, restart Jellyfin and reload the web client once (Ctrl+Shift+R).

To check that it is loaded, open the browser console (F12) on the Jellyfin page and run `window.__clipperLoaded`:
it prints `true`. The log also says `Clipper: added the clip button script to the web client` the first time the
page is served.

If your web client is not served by this Jellyfin server (for example a separately hosted jellyfin-web), load the
script yourself, e.g. with a JavaScript injector plugin:

```js
const s = document.createElement('script');
s.src = 'https://your-server/Clipper/clipper.js';
document.head.appendChild(s);
```

## Using it

### Making a clip

1. Play a video and open the player controls.
2. Click ✂. Playback pauses and the dialog opens with a 30 second range starting just before where you were.
3. Adjust the range. Drag along the preview's scrub bar to check what is in it, or press play.
4. Enter a title, pick the library (Clipper remembers your last choice) and the quality, and click **Create clip**.
5. When it says **Saved**, the clip is already in the library. Closing the dialog resumes playback.

### Chapters

1. Click the chapter chip next to the play controls (it says **Add chapters** while a video has none).
2. **Add** creates a chapter from where you are watching (or right after the chapter you are in) for up to a minute.
   Name it, adjust the region and save.
3. Hover a chapter in the list for **clip**, **edit** and **delete**.

![The chapter list](docs/chapters-panel.png)

![Editing a chapter](docs/chapter-editor.png)

Keyboard: in the dialogs the player's shortcuts are disabled. `Esc` closes a dialog or the chapter list. On a focused
timeline handle, `←`/`→` move it by 0.1 s, with `Shift` by 1 s, and `PgUp`/`PgDn` by 10 s. On the preview's scrub bar,
`←`/`→` step 1 s (`Shift`: 5 s) and `Space` plays or pauses.

## Where clips are saved

Clips go into a folder inside the chosen library (`Saved Clips` by default):

| Library type | Layout |
| --- | --- |
| Movies | `<library>/Saved Clips/<Title>/<Title>.mp4` (one folder per clip, as Jellyfin expects movies) |
| Home videos, music videos, mixed | `<library>/Saved Clips/<Title>.mp4` |

- *Precise* clips are `.mp4`. *Fast* clips keep the source's container family: `.mp4` for MP4/M4V/MOV sources,
  `.mkv` for everything else.
- Titles are turned into safe file names (characters that are invalid on Windows, macOS or Linux are removed).
  Existing names get a number: `Title (2).mp4`. The exact title is kept in the file's metadata and in the `.nfo`.
- **Jellyfin reserves some folder and file names for extras.** Videos in folders called `Clips`, `Extras`,
  `Trailers`, `Scenes`, `Shorts`, `Featurettes`, `Samples`, `Interviews`, `Other` (and a few more), or with names
  ending in `-clip`, `-trailer`, `-sample` and the like, are treated as extras of another item and hidden. A
  top-level `Clips` folder in a home video library can even make the library scan loop endlessly. That is why the
  default folder is `Saved Clips`. Clipper puts `Saved ` in front of reserved folder names and ` (clip)` after
  reserved file names automatically.
- After saving, Clipper refreshes the folder the clip landed in, so it appears within seconds, even with real-time
  monitoring turned off. The very first clip in a library that was empty at its last scan triggers a library scan,
  because Jellyfin has not indexed that folder yet.

## Settings

**Dashboard → Plugins → Clipper**

![Settings](docs/settings.png)

| Setting | Default | |
| --- | --- | --- |
| Allow non-administrators to create clips | off | Lets every user clip (still limited to items and libraries they can access). |
| Allow non-administrators to edit chapters | off | Lets every user add, edit and delete chapters. Everyone sees them. |
| Libraries | all eligible | Which movie / home video / music video / mixed libraries can be picked. |
| Clips folder | `Saved Clips` | Folder inside the library, e.g. `Saved Clips/Favorites`. Empty = library root. |
| Write .nfo | on | Exact title, plot with the source and times, `Clip` tag. |
| Full library scan after each clip | off | Instead of refreshing just the clip's folder. |
| Start before current position | 5 s | Where the suggested range starts. |
| Default clip length | 30 s | |
| Maximum clip length | 0 (no limit) | |
| Default quality | Precise | Users can switch per clip. |
| x264 preset / CRF | veryfast / 20 | For *Precise* clips. |
| Maximum height | 1080 | Larger sources are scaled down. 0 = keep the source size. |
| Audio bitrate | 192 kbps | AAC stereo. |
| Tone-map HDR | on | Software tone-mapping (zscale, PQ and HLG) of HDR sources for clips, previews and thumbnails. Falls back to no tone-mapping if the ffmpeg build cannot do it. |
| Clips encoded at once | 1 | Further clips wait in a queue. |
| Add the clip button to the web client | on | Turn off only if you load `/Clipper/clipper.js` some other way. |

## API

All endpoints need a logged-in user (`Authorization: MediaBrowser ... Token="..."`, or `ApiKey=` for media URLs).

| Method | Path | |
| --- | --- | --- |
| GET | `/Clipper/clipper.js` | The web client script (anonymous). |
| GET | `/Clipper/Status` | `{ CanClip }` for the current user. |
| GET | `/Clipper/Context?itemId=` | What is playing on the calling device (or `itemId`), duration, position, audio tracks, target libraries, defaults. |
| GET | `/Clipper/NowPlaying` | What the calling device is playing: duration, chapters, trickplay info and the user's permissions. |
| GET | `/Clipper/Frame?itemId=&seconds=&width=` | JPEG of one frame. |
| GET | `/Clipper/Preview?itemId=&startSeconds=&endSeconds=&audioStreamIndex=` | Seekable low-resolution MP4 of a range (max 5 minutes), cached for two hours. |
| POST | `/Clipper/Clips` | `{ ItemId, MediaSourceId?, StartSeconds, EndSeconds, Title, TargetId, Mode: "encode" \| "copy", AudioStreamIndex? }`. Returns a job. |
| GET | `/Clipper/Jobs`, `/Clipper/Jobs/{id}` | Job state and progress. |
| DELETE | `/Clipper/Jobs/{id}` | Cancel a job. |
| GET | `/Clipper/Chapters/{itemId}` | A video's chapters. |
| POST | `/Clipper/Chapters/{itemId}` | Add a chapter: `{ Name, StartSeconds, EndSeconds }`. Overlapping, too short (< 1 s) or nameless chapters are refused with a message. |
| PUT | `/Clipper/Chapters/{itemId}/{chapterId}` | Change a chapter's name and region. |
| DELETE | `/Clipper/Chapters/{itemId}/{chapterId}` | Delete a chapter. |

## Building

```sh
dotnet test -c Release                                   # unit tests + ffmpeg integration tests (skipped without ffmpeg)
dotnet publish src/Jellyfin.Plugin.Clipper -c Release -o publish
python3 scripts/package.py --version 1.0.0.0 --publish-dir publish --out dist
```

Requires the .NET 10 SDK. The plugin compiles against Jellyfin 12.0.0 by default so it loads on every 12.x server.
Use `-p:JellyfinVersion=12.4.0` to compile against a newer version.

**Releasing:** add a `## 1.1.0` section to [CHANGELOG.md](CHANGELOG.md), then either push a tag such as `v1.1.0` or
open **Actions → Release → Run workflow** and enter `1.1.0`. The *Release* workflow runs the tests, builds the zip,
publishes a GitHub release (notes taken from the changelog) and adds the version to `manifest.json`.

## How it works

- A small ASP.NET controller in the plugin (`/Clipper/...`) does everything on the server: it finds what the calling
  device is playing through Jellyfin's session manager, resolves the media file, validates permissions and runs
  ffmpeg (`-ss` input seeking, so clips start quickly even deep into a long movie).
- Encodes run as background jobs, write to Jellyfin's cache folder first and are moved into the library when done,
  so half-written files never appear in the library.
- A middleware placed in front of Jellyfin's pipeline adds the script tag to `index.html` as it is served (asking
  for an uncompressed, non-cached copy so it can edit it); the file on disk is never touched.
- Chapters are stored per video as JSON in Jellyfin's data folder (`data/clipper/chapters/`), so they survive plugin
  updates. They are separate from the chapters embedded in media files, which Jellyfin keeps showing as usual on videos
  without Clipper chapters.
- The carved seek bar is drawn underneath Jellyfin's own slider, which keeps handling seeking, so the knob and the
  segments line up exactly.
- The client script watches for the video player's controls, adds the button and talks to the API through the web
  client's own `ApiClient`. The current position comes from the player's position display, refined with the video
  element's time when the two agree (they differ while transcoding).

## License

GPL-3.0, like Jellyfin. See [LICENSE](LICENSE).
