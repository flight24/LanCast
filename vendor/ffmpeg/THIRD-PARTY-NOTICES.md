# Third-party notices and source information

## Capture and raw image processing

System playback audio is captured through Windows WASAPI loopback using NAudio.Wasapi and NAudio.Core 2.2.1 (MIT). Source: https://github.com/naudio/NAudio/tree/v2.2.1 . License: `LICENSE-NAudio.txt`. Audio is normalized to 48 kHz stereo PCM and encoded to AAC by bundled FFmpeg; microphone capture is not used.

LanCast uses the Windows Graphics Capture API with SharpDX 4.2.0 (MIT license) for Direct3D interop, and OpenCvSharp/OpenCV 4.14.0.20261127 (Apache-2.0) for raw BGRA image resizing. License copies: `LICENSE-SharpDX.txt`, `LICENSE-OpenCvSharp.txt`, `LICENSE-OpenCV.txt`. Sources: https://github.com/sharpdx/SharpDX, https://github.com/shimat/opencvsharp, https://github.com/opencv/opencv. No OpenCV VideoCapture/VideoWriter APIs are used; its optional videoio FFmpeg plugin is excluded from the application bundle. All video and audio encoding is performed through the separately bundled FFmpeg executable.

LanCast separately launches the unmodified FFmpeg 8.1.4 command-line program. FFmpeg was obtained from the Windows x64 LGPL build listed below. The compressed copy bundled in LanCast is a lossless GZIP wrapper; the application verifies the uncompressed executable's SHA-256 before running it.

## FFmpeg

- Upstream project: <https://ffmpeg.org/>
- Upstream release source, FFmpeg 8.1.4: <https://github.com/FFmpeg/FFmpeg/tree/n8.1.4>
- Corresponding FFmpeg source archive: <https://github.com/FFmpeg/FFmpeg/archive/refs/tags/n8.1.4.tar.gz>
- Windows x64 LGPL binary distribution: <https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-12-05-12-43>
- Build and configuration scripts: <https://github.com/FFmpeg-Builds/FFmpeg-Builds/tree/451e14d68f79cb7aa7916ff7f50961fc306ffb1f>
- Exact Windows x64 LGPL archive SHA-256: `9d96424dd6d50e5a6992a09c9af0a74ada29c434478d6e5b5bac6980a839b2af`.
- Bundled `ffmpeg.exe` SHA-256: `d30204d25b85f6f26b6044702d7ba2d2a1285f906fb8bb47223d018acd1ffe12`.
- FFmpeg and build-specific license text: [`LICENSE.txt`](LICENSE.txt).

FFmpeg is distributed under the GNU Lesser General Public License; the selected build identifies its license as LGPL v3. FFmpeg is not linked into the LanCast assembly; the Windows executable communicates with it using operating-system process pipes. FFmpeg's matching upstream source and the scripts used for the corresponding Windows build are available using the immutable release and source links above.

The included FFmpeg build's configure script disables the GPL-only `libx264` and `libx265` encoders. The H.264 software fallback uses OpenH264, which has a separate BSD-2-Clause license.

## OpenH264

- Project: <https://github.com/cisco/openh264>
- Version pinned by the FFmpeg-Builds recipe: `v2.7.0`.
- Corresponding source: <https://github.com/cisco/openh264/tree/1bca62311e447fd9c39fc93de2c4b96cd5ce971c>
- License: [`LICENSE-OpenH264.txt`](LICENSE-OpenH264.txt).

The included OpenH264 code is the source-built library enabled by the FFmpeg-Builds LGPL variant; it is not Cisco's separately distributed codec binary. Cisco's binary-specific download and patent terms therefore do not apply to that source-built component. Video patent rules vary by jurisdiction; no patent clearance is provided with this application.

This notice identifies the upstream, pinned source and the Windows build recipe for users wishing to obtain and rebuild the matching components.
