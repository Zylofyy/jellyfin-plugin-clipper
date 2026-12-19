# Clipper for Jellyfin

[![Build](https://github.com/Zylofyy/jellyfin-plugin-clipper/actions/workflows/build.yml/badge.svg)](https://github.com/Zylofyy/jellyfin-plugin-clipper/actions/workflows/build.yml)

Cut clips out of whatever you are watching, without leaving the player.

Clipper adds a ✂ **Create clip** button to the Jellyfin web video player. It opens a clipping dialog that starts
around the current playback position: drag the range on the timeline (or type exact times), check the first and
last frame, preview the clip, give it a title, pick the library to save it to and hit **Create clip**. The server
cuts it with Jellyfin's own ffmpeg, saves it into the library and refreshes the library so the clip shows up within
seconds.

![The clip dialog](docs/clip-dialog.png)

<p align="center"><img src="docs/player-button.png" alt="The clip button in the player controls" width="480"></p>

## Features

- **Clip button in the video player**, next to the settings button. It is only shown to users allowed to clip.
- **Range picker that starts where you are**: by default the clip starts 5 seconds before the current position and
  lasts 30 seconds (both configurable). A zoomable timeline shows the clip and the spot you were watching. Drag the
  handles or the whole range, nudge by ±1 s or ±0.1 s, use arrow keys on the handles, or type `1:02:03.4`.
- **Start and end frame thumbnails**, extracted on the server, so you can see exactly where the clip begins and ends.
- **Preview**: a quick low-resolution encode of the range plays right in the dialog.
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
- **Permissions**: administrators only by default. Non-administrators can be allowed too: they can only clip items
  they can watch and only save to libraries they have access to, and they never see server paths.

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

Jellyfin plugins cannot add buttons to the web client on their own, so Clipper's script has to be loaded into
jellyfin-web. Clipper does this automatically in one of two ways:

1. **[File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) plugin (recommended).**
   If it is installed, Clipper registers with it and the script is added to the page as it is served. No files are
   modified.
2. **Otherwise Clipper adds one `<script>` tag to jellyfin-web's `index.html`** at startup and removes it again when
   the plugin is uninstalled. This needs write access to the web folder. That is the case for the official Docker
   image and most installs, but not when Jellyfin runs as a user that cannot write there. Look for
   `Clipper: client script added to jellyfin-web index.html` in the log. You can turn this off in the plugin
   settings.

If neither works, load the script yourself: add `<script defer src="../Clipper/clipper.js"></script>` to
`index.html`, or give a JavaScript injector plugin this snippet:

```js
const s = document.createElement('script');
s.src = '../Clipper/clipper.js';
document.head.appendChild(s);
```

After installing, reload the web client (hard refresh) once.

## Using it

1. Play a video and open the player controls.
2. Click ✂. Playback pauses and the dialog opens with a 30 second range starting just before where you were.
3. Adjust the range, check the start/end frames or click **Preview**.
4. Enter a title, pick the library (Clipper remembers your last choice) and the quality, and click **Create clip**.
5. When it says **Saved**, the clip is already in the library. Closing the dialog resumes playback.

Keyboard: in the dialog the player's shortcuts are disabled. `Esc` closes the dialog. On a focused timeline handle,
`←`/`→` move it by 0.1 s, with `Shift` by 1 s, and `PgUp`/`PgDn` by 10 s.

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
| Allow non-administrators | off | Lets every user clip (still limited to items and libraries they can access). |
| Libraries | all eligible | Which movie / home video / music video / mixed libraries can be picked. |
| Clips folder | `Saved Clips` | Folder inside the library, e.g. `Saved Clips/Favorites`. Empty = library root. |
| Write .nfo | on | Exact title, plot with the source and times, `Clip` tag. |
| Full library scan after each clip | off | Instead of refreshing just the clip's folder. |
| Start before current position | 5 s | Where the suggested range starts. |
| Default clip length | 30 s | |
| Maximum clip length | 600 s | 0 = unlimited. |
| Default quality | Precise | Users can switch per clip. |
| x264 preset / CRF | veryfast / 20 | For *Precise* clips. |
| Maximum height | 1080 | Larger sources are scaled down. 0 = keep the source size. |
| Audio bitrate | 192 kbps | AAC stereo. |
| Tone-map HDR | on | Software tone-mapping (zscale, PQ and HLG) of HDR sources for clips, previews and thumbnails. Falls back to no tone-mapping if the ffmpeg build cannot do it. |
| Clips encoded at once | 1 | Further clips wait in a queue. |
| Edit index.html | on | Fallback injection when File Transformation is not installed. |

## API

All endpoints need a logged-in user (`Authorization: MediaBrowser ... Token="..."`, or `ApiKey=` for media URLs).

| Method | Path | |
| --- | --- | --- |
| GET | `/Clipper/clipper.js` | The web client script (anonymous). |
| GET | `/Clipper/Status` | `{ CanClip }` for the current user. |
| GET | `/Clipper/Context?itemId=` | What is playing on the calling device (or `itemId`), duration, position, audio tracks, target libraries, defaults. |
| GET | `/Clipper/Frame?itemId=&seconds=&width=` | JPEG of one frame. |
| GET | `/Clipper/Preview?itemId=&startSeconds=&endSeconds=&audioStreamIndex=` | Fragmented MP4 preview (max 5 minutes). |
| POST | `/Clipper/Clips` | `{ ItemId, MediaSourceId?, StartSeconds, EndSeconds, Title, TargetId, Mode: "encode" \| "copy", AudioStreamIndex? }`. Returns a job. |
| GET | `/Clipper/Jobs`, `/Clipper/Jobs/{id}` | Job state and progress. |
| DELETE | `/Clipper/Jobs/{id}` | Cancel a job. |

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
- Encodes run as background jobs, write to Jellyfin's temp folder first and are moved into the library when done,
  so half-written files never appear in the library.
- The client script watches for the video player's controls, adds the button and talks to the API through the web
  client's own `ApiClient`. The current position comes from the player's position display, refined with the video
  element's time when the two agree (they differ while transcoding).

## License

GPL-3.0, like Jellyfin. See [LICENSE](LICENSE).
