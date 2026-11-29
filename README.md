# Apollo Manager

> **Beta (`v0.2.0b`)** — A modern, standalone desktop manager for classic Sony Network Walkman players (Windows 10/11), built from scratch to replace Sony SonicStage / X-app, OpenMG Jukebox, and MP3 File Manager.

---

## What Apollo Manager Does

- **Direct Music Transfers (`PC <-> Walkman`):** Transfer tracks into any supported codec (MP3, ATRAC3, ATRAC3plus `48–352 kbps`, `44.1 kHz` Stereo) directly to your player's `OMGAUDIO` database with full tag preservation — or export non-protected tracks back from your Walkman to your PC.
- **No VMs:** Works natively on modern Windows 10/11 and your Walkman isn't tied to a single PC's library.
- **Intuitive Drag-and-Drop:** Drag-and-drop staging, file management, and custom collection/group ordering on your player.
- **Built-In Standalone ATRAC3plus Encoder:** Encodes `48–352 kbps` ATRAC3plus natively in C#. On Gen 3 MagicGate players, Apollo safely reuses existing signed `0x0001` slots on your player or allocates new ones if you have the Sony OpenMG runtime installed on your machine *(see [OpenMG Secure Module for ATRAC3plus Slots](#openmg-secure-module-for-atrac3plus-slots) below to install it yourself!)*.
- **Hardware Safety First:** Automatic pre-write `OMGAUDIO` table backups, FAT16 Boot Parameter Block (BPB) protection against Windows-format `FORMAT ERROR` bricks, disk flushes, and strict volume-serial verification.
- **My Library & Audio Player:** Browse your local music library in almost any format (`.mp3`, `.flac`, `.wav`, `.ogg`, `.opus`, `.m4a`, `.aac`, `.alac`, `.wma`, `.aiff`, `.wv`, `.ape`, `.oma`, `.aa3`, `.omg`, `.at3`, `.at9`, `.aea`) with instant playback — including direct playback of tracks stored on your connected Walkman — synchronized `.LRC` lyrics, and a built-in **Tags & Covers** editor.
- **Batch Codec Converter:** Convert local tracks offline between ATRAC3plus, ATRAC3, ATRAC1, MP3, WAV, and FLAC in the background without freezing the app.
- **Fast Multi-Threaded Transcoding:** Parallel CPU encoding paired with serialized USB writes lets you transcode and upload your library quickly *(tested: 56 FLAC tracks from Meteora 20th Anniversary Edition transcoded to ATRAC3plus and transferred in 12 minutes on a 2018 Ryzen 7 2700).*
- **`.NWM` Screensaver Utilities:** Import, validate, and export `.nwm` Walkman OLED animations (supported models include `NW-E400`/`NW-E500` and `NW-A600`).
- **Community Dump Wizard:** Export a scoped diagnostic `.zip` to help add support for new Walkman models *(collects USB IDs, FAT BPB info, Walkman system folder listing, and `OMGAUDIO` table headers — none of your audio files or unrelated personal USB files).*
- **And much more is coming, so stay tuned!**

---

## Supported Walkman Models

| Series | Models | Support Tier | Notes |
| :--- | :--- | :---: | :--- |
| **NW-E400** | `NW-E403`, `NW-E405`, `NW-E407` | **Verified** | Tested on live hardware (MP3, ATRAC3, ATRAC3+ via slot recycling or OpenMG slot allocation, direct playback, Player→PC export, `.NWM` upload, delete/reorder). |
| **NW-E500** | `NW-E503`, `NW-E505`, `NW-E507` | **Verified** | Tested on live hardware (MP3, ATRAC3, ATRAC3+ via slot recycling or OpenMG slot allocation including freshly formatted units, direct playback, Player→PC export, delete/reorder). |
| **NW-HD3 / HD5** | `NW-HD3`, `NW-HD5` | **Experimental** | Pre-seeded `OMGAUDIO` v1 profile — not yet hardware-verified. Back up your drive before writing. |
| **NW-A600** | `NW-A605`, `NW-A607`, `NW-A608` | **Experimental** | Pre-seeded profile — not yet hardware-verified. Back up before writing. |
| **NW-A1000–A3000** | `NW-A1000`, `NW-A1200`, `NW-A3000` | **Experimental** | Pre-seeded profile — not yet hardware-verified. Back up before writing. |
| **NW-E000** | `NW-E002`, `NW-E003`, `NW-E005` | **Experimental** | Pre-seeded profile — not yet hardware-verified. Back up before writing. |

> **Have an untested or unrecognized Sony Walkman?** Connect it, open **Device & System -> Dump Wizard**, and submit the generated diagnostic `.zip` via our [Walkman Telemetry Submission Form](https://tally.so/r/ArBeRN) (or attach it to a GitHub Issue).

---

## Download & Quick Start (Windows 10 / 11 x64)

Both release packages are **self-contained** — you do **not** need to install `.NET` or SonicStage for MP3 transfers or recycling existing ATRAC3plus slots.

1. Download either package from **GitHub Releases**:
   - **Portable:** `ApolloManager-0.2.0b-win-x64-portable.zip` — extract anywhere and run **`Apollo Manager.exe`**.
   - **Installer:** `ApolloManager-0.2.0b-win-x64-setup.exe` — installs with Start Menu / Desktop shortcuts and a standard Windows Uninstaller.
   - *(Optional)* Verify your download against **`SHA256SUMS.txt`**.
2. **Windows SmartScreen Notice:** Because Apollo Manager is a free, unsigned open-source beta, Windows Defender SmartScreen may display *"Windows protected your PC"* on first run. Click **More info -> Run anyway** (you can optionally verify the SHA-256 checksum first).
3. **Back Up Your Player First:** Before making your first transfer on any vintage Walkman, copy its entire USB drive to a safe backup folder on your PC.
4. **Connect & Transfer:** Plug in your Walkman over USB, select it in **File Manager**, drag tracks or folders from your PC library, and click **Transfer** (or **Update** after reordering collections/tags). You can also swap Source/Destination to export non-protected tracks back to your PC.

> **Beta Notice:** Apollo Manager `v0.2.0b` is an active public beta. Features marked with a **`WIP`** badge (such as the interactive OLED pixel editor, Firmware tools, Artist Link, and AAL encoding) are planned for later releases.

---

## OpenMG Secure Module for ATRAC3plus Slots

Gen 3 MagicGate Walkmans (`NW-E400` / `NW-E500` series) require hardware-authenticated `0x0001` "slots" in `MACLIST0.DAT` to play native ATRAC3 / ATRAC3plus tracks.

- **MP3 Mode (Zero Dependencies):** MP3 transfers (`0xFFFE`) work on any initialized player without OpenMG or SonicStage installed.
- **Recycling Existing ATRAC3plus Slots (Zero Dependencies):** If your player already has ATRAC3 / ATRAC3plus tracks (or freed slots left over from previous transfers), Apollo reuses those signed slots automatically with zero extra software.
- **Allocating New Slots (Freshly Formatted Player or Exceeding Current Slot Count):**
  1. **Where to get the runtime:** The 32-bit OpenMG COM components are provided by **Sony SonicStage** (such as *SonicStage 4.3* / *SonicStage 4.3 Ultimate*) or Sony's standalone **OpenMG Secure Module** installer — available from your original Sony Walkman software CD or community preservation archives such as [minidisc.wiki](https://www.minidisc.wiki/) and the Internet Archive. *(Apollo Manager never bundles or downloads proprietary Sony binaries.)*
  2. **Install once — no SonicStage UI or VM needed:** Run the installer once directly on your **Windows 10/11 host** so Windows registers the 32-bit OpenMG Secure Module (`hdwmcom.dll` / `pfcom.dll` / `omgmisc.dll`). You **never** need to launch SonicStage or set up a Windows XP virtual machine — Apollo calls the registered Windows runtime directly.
  3. **Allocate slots in Apollo:** Reconnect your Walkman and start your ATRAC3plus transfer in Apollo — or open **Device & System -> Allocate ATRAC3+ Slots** to pre-allocate slots in advance. Apollo invokes its lightweight, self-contained 32-bit helper (`tools/openmg-icv-worker/Walkman.OpenMgIcvWorker.exe`) to request new signed slots and cleans up any temporary files automatically.
  4. **Prefer zero extra software?** If OpenMG is not detected when new slots are needed, Apollo displays a prompt allowing you to locate your installer, open this guide, or switch directly to **MP3 Mode**.

---

## Building From Source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64:

```powershell
dotnet test "WalkmanUtility.sln" -c Release -m:1
.\build\package-win-x64.ps1
```

> *External codec binaries (`codecs/libmp3lame.dll`, `tools/atracdenc/atracdenc.exe`, and `tools/vgmstream/vgmstream-cli.exe`) are excluded from Git and distributed in the official Release archives — see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for exact upstream versions and download links.*

Build outputs are staged in `dist/`. For engineering and dependency governance details, see [docs/ARCHITECTURE_AND_AUDIT.md](docs/ARCHITECTURE_AND_AUDIT.md).

---

## Acknowledgments & Prior Art

Apollo Manager stands on the shoulders of decades of open-source Walkman, ATRAC, and MiniDisc preservation work:

- **[minidisc.wiki](https://www.minidisc.wiki/)** — Comprehensive hardware, format, and Sony Walkman/MiniDisc community documentation.
- **[FFmpeg](https://ffmpeg.org/)** — Publicly documented ATRAC3/ATRAC3plus and OpenMG `.oma` container/format specifications (`omadec` / `atrac3plus`).
- **[vgmstream](https://github.com/vgmstream/vgmstream)** — Universal game & proprietary audio decoding (`.oma` playback/export support).
- **[atracdenc](https://github.com/dcherednik/atracdenc)** — Open-source ATRAC1/ATRAC3 encoder and psychoacoustic reference work.
- **[JSymphonic](https://sourceforge.net/projects/symphonic/)**, **[linux-minidisc](https://github.com/glaubitz/linux-minidisc)**, and **[netmd-js / Web MiniDisc Pro](https://github.com/cybercase/netmd-js)** — Pioneering open-source `OMGAUDIO` and Sony portable audio interoperability projects.
- **[nwm-manager](https://github.com/asivery/nwm-manager)** — Documentation of Sony Walkman OLED animation containers.

---

## License & Third-Party Notices

- Apollo Manager's source code is licensed under the **MIT License** — see [LICENSE](LICENSE).
- Third-party libraries and external codec tools (`LAME`, `atracdenc`, `vgmstream`, `FFmpeg`, `mpg123`, `Xiph.Org` codecs, and managed NuGet packages) are documented with full upstream source links and license texts in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md), [codecs/LICENSE_BOUNDARY.md](codecs/LICENSE_BOUNDARY.md), and [tools/LICENSE_BOUNDARY.md](tools/LICENSE_BOUNDARY.md).
