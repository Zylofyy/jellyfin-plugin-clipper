# Changelog

Release notes for each version. The release workflow uses the section matching the version it releases
for the GitHub release and the changelog shown in Jellyfin's plugin catalog.

## 1.0.0

First release of Clipper, for Jellyfin 12.x.

- Create clip button in the web video player.
- Clip dialog that starts around the current position: zoomable timeline, start and end frame thumbnails,
  preview, title and library picker.
- Precise (frame-accurate H.264/AAC MP4) or fast (stream copy) clips, with a choice of audio track.
- Clips are made in the background with progress, a queue and cancel.
- Clips are saved into the chosen library with an .nfo and show up within seconds.
- HDR (PQ and HLG) is tone-mapped to SDR.
- Administrators only by default; other users can be allowed.
