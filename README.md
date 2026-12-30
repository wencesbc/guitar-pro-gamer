# Guitar Pro Gamer

[Download the latest release](https://github.com/wencesbc/guitar-pro-gamer/releases/latest) · [Guía en español](README.es.md)

Practice Guitar Pro songs with a real guitar. Follow notes and chords down a 3D fretboard, hear the guide track, and get feedback on pitch and timing. The app includes a guitar amp, a tuner and a chord change trainer.

## Start playing

1. Download the archive for your system and extract the entire folder. The runtime is included.
2. Connect your guitar to an audio interface. In **Settings**, select the input and allow microphone access. On 64-bit Windows you can switch **Audio driver** to **ASIO** for low-latency full-duplex ASIO (input and output channel selection, real-time C# amp DSP, Godot click/backing mix bridge, and native control panel). On Linux with PipeWire/JACK you can switch **Audio driver** to **JACK / PipeWire (low latency)** for direct full-duplex real-time audio with configurable buffer size and sample rate (`32–1024` samples, `44.1–192 kHz`) and zero PulseAudio/Godot buffering. On macOS, choose **CoreAudio (low latency)** for direct input and output with selectable input channels. If you use separate devices, the game converts the guitar signal to the output sample rate. In **Amp and sounds**, you can also chain external **VST3** (and macOS AudioUnit) effect or amp-sim plugins—with optional **Bypass built-in amp** for clean DI routing, native plugin UI windows, per-slot bypass/reordering, and preset state persistence. You can listen to a song without connecting a guitar.
3. Choose **Start lesson** for open strings, or open **Library** to pick a song. Use **Start here** for single-note tracks up to fret 5 that average at most 100 notes per minute.
4. Choose **My level** to let the app select a track. You can override **Auto** for each song and level. Selecting a song in the library plays its recording if available. Press **Stop** or `Esc` to silence it. **Preview** synchronizes the mini fretboard with the recording or guide notes at normal speed and leaves your practice position intact.

Selecting a preset restores its plugin chain. Presets without plugins clear the chain and enable the built-in amp. If the native host is unavailable, the built-in amp remains usable. To start without loading plugins, set `GPG_DISABLE_VST=1`. This preserves saved plugin settings.

| Platform | Open after extracting |
| --- | --- |
| Linux x64 | Run `./GuitarProGamer.x86_64` from the extracted folder. |
| Windows x64 | Open `GuitarProGamer.exe`. |
| macOS Intel or Apple Silicon | Open `Guitar Pro Gamer.app`. |

Windows builds are unsigned. The macOS app has an ad hoc signature and has not been notarized by Apple.

**English is the default language.** Choose **Settings → Language → Español** to switch to Spanish. The app remembers your choice. The `--lang=en` and `--lang=es` launch arguments override it for one session.

## Import songs

If your songs are in a ZIP archive, extract it first. To try a single song, drag a Guitar Pro file onto the app window. The app copies it into your library and opens it.

### Guitar Pro and converted songs

1. Open **Library → + Add songs**.
2. Choose **Add files…** for one or more `.gp3`, `.gp4`, `.gp5`, `.gpx`, `.gp` or `.rsong` files. For an entire collection, choose **Add folder** and select the extracted folder. The app searches its subfolders too.
3. Search for the song by title or artist. Select a track or leave **Auto** selected, then choose **Listen**, **Learn** or **Play**.

Keep each converted song in its own folder with its audio, cover and metadata. Select `song.rsong` to copy the whole package. Older packages still work.

### Rocksmith packages (.psarc)

1. Choose **Library → + Add songs → Import .psarc songs** and click **+ Add files**. For a whole folder, choose **Library → Manage → Convert a folder…** or drag the folder onto the window. Dropping a folder always opens the Rocksmith converter.
2. Select **Convert the audio too** to include the backing track. Wwise Vorbis `.wem` audio is repackaged directly to `.ogg` by the built-in C# decoder (`Ww2Ogg.Core`) without needing external binaries. `vgmstream-cli` and `ffmpeg` are only used as an optional fallback for non-Vorbis `.wem` files (discovered natively on `PATH`, the app folder, and on Windows `WinGet\Links`). You can convert the notes alone by unchecking it.
3. Click **▶ Convert**, wait for the queue to finish, then return to **Library → Filters → Playable** to find the song.

The converter supports single-song packages with guitar or bass arrangements in XML or SNG. Multi-song archives such as `songs.psarc` are unsupported. **Filters → Not converted** shows packages in your songs folder and, on Linux, in the Steam DLC folder.

### Find a missing song

Clear the search and filters, then choose **Library → Manage → Rescan** and close the dialog. Use **Restore hidden songs** if you previously hid a song. Click **Open folder** to see where the app stores its copies. The default is `GuitarProGamer/songs` inside your music folder. **Change folder…** sets a new library location. Importing leaves your original files in place.

## Practice modes

- **Listen** plays the selected track without scoring. The colored tail behind a fret number shows how long to hold the note. Pick repeated notes again unless they are tied, shown in parentheses.
- **Learn** waits for each note or chord. The backing track keeps playing if you hit within 200 ms of the target. The results show how many targets you completed, got right on the first try or skipped.
- **Play** in the library starts **Challenge**, which scores timing and pitch. The combo meter celebrates five hits. At 10, 20 and 30 hits it unlocks ×2, ×3 and ×4 for subsequent notes. A miss or wrong note breaks the streak. Full runs from the beginning with the original track at 100% speed or faster qualify for records. Practice runs still earn XP.

Select a bar in the results chart and choose **Practice** to repeat it in Learn with a bar of context on each side when available.

**Free play**, in the main menu, needs no song and keeps no score. It shows the note you play, how many cents it is off and where it falls on the fretboard, using the tuning set in **Settings**. It names single notes, not chords. A pitch can be played in several places, so the position shown is the most likely one. Press `Esc` to go back.

## Bundled lessons

The four lessons in [`songs/`](songs/) are **Open Strings**, **Ode to Joy (Easy, Two Strings)**, **Basic Chords (Em, Am, D, G)** and **Easy Road (Basic Chords)**. The last lesson includes separate strumming and melody tracks.

## Build from source

Use Godot 4.7.2 with .NET support and the .NET 10 SDK. On Linux, use PulseAudio or PipeWire for audio.

```
dotnet build                      # or open GuitarProGamer.sln in Rider and build
godot-mono --path .               # or open the project in the Godot editor
```

> **Arch/CachyOS note:** if `dotnet build` fails with *“Workload set version … has missing manifests”* (a broken system
> workload install, unrelated to this project) either run `sudo dotnet workload repair`, or build with
> `MSBuildEnableWorkloadResolver=false dotnet build` (the same variable works when launching Rider / Godot).
> The project adds the local Godot packages as a restore source when the Arch package directory exists.

## Desktop releases

[Desktop release](.github/workflows/desktop-release.yml) runs the seven automated suites and packages Linux x64, Windows x64 and universal macOS on pull requests to `master`. A push to `master` repeats those checks and publishes the three downloads, SHA256 checksums and generated notes. Pull requests cannot publish.

Each PR provides a universal macOS ZIP under **Actions → Desktop release → Artifacts** for seven days. The macOS job checks both executable architectures, launches the exported app, loads CoreAudio and runs simulated audio tests. To check a physical interface, play with the same input and output device, then try a USB input with the built-in speakers.

Each release increments the patch number of the latest stable `vX.Y.Z` tag. The build sets the Godot and .NET versions in a temporary copy. Rerunning the workflow on a published commit skips publication. To retry a failed build, run **Actions → Desktop release → Run workflow** on `master`.

On Linux with .NET 10, Git, curl, zip and unzip, run `ci/desktop.sh v0.1.2` to test and package the committed HEAD locally. It downloads the pinned Godot editor and templates and writes to `bin/releases/v0.1.2/`. Set `GODOT_CACHE` to an absolute directory to reuse the verified downloads.

## Controls

Playback hides the controls by default. Click to pause and show them again. **Controls** opens track selection, bar navigation, visual aids and volume controls.

* `H` hear the target in Learn · `N` skip it · `T` tuner.
* `L` loop the current bar or leave the loop · `R` restart the song or loop.
* Enable guitar navigation in **Settings** to use the first and sixth strings to move backward and forward on pause and results screens. Strum to select.

* `Space` play / pause · `Esc` pause menu · `Ctrl+F` search songs.
* The colored tail behind a fret number shows how long to let the string ring. Pick each repeated note again unless it is tied (shown in parentheses).
* Drag up/down over the highway to move through the song · mouse wheel = one beat · `Ctrl` + wheel = note spacing.
* Bar strip (top): click = jump, drag = choose a block to repeat, double-click = clear it.

## Code layout (`src/`)

| Folder | Contents |
|---|---|
| `Core/` | `Cfg` (settings + progress JSON), `I18n` / `I18nEs` (translations, printf-style formatter) |
| `Songs/` | song model, Guitar Pro readers (`GpBinary`, `GpifReader`), `TrackBuilder`, chords, catalog, `.rsong` I/O |
| `Audio/` | `AudioEngine` (amp chain on Godot buses), `AmpDsp` / `VstRack` (multi-plugin VST3 / AudioUnit host via `OwnAudioVst`), `AsioSamples` / `AsioNative` / `AsioSession` (optional Win64 full-duplex ASIO), `CoreAudioNative` / `CoreAudioSession` (macOS), `JackNative` / `JackSession` (optional Linux full-duplex JACK / PipeWire), `Dsp` (FFT, YIN), `Analyzer` (thread), `SynthBank` (click + guide) |
| `Game/` | `SongPlayer`, `GameSession`, `GameJudge` (scores what you play), chord helpers |
| `Convert/` | `.psarc` reader, Rocksmith XML / SNG arrangement parsers, built-in `WemDecoder` (`.wem` → `.ogg`) and converter |
| `Ui/` | `Main` (root), `Highway3D` (the 3D highway), `HudOverlay`, `GameScreen`, menu / library / result screens, dialogs |
| `Tests/` | `SelfTest` (parsers, DSP, round trips, `.psarc` conversion) |

Shaders live in `shaders/` (neon gems, frames, floor, animated backdrop and menu poster lighting).
Menu styling lives in `src/Ui/Stage.cs` and `src/Ui/UiSkin.cs`. The artwork and Fira Sans fonts ship in `art/` with the [font license](art/OFL.txt).
The UI is built in code. `scenes/Main.tscn` only hosts the `Main` node.

The [UI and UX audit](docs/ui-ux-audit.md) records observations from an earlier development build.

## Tests

Run the following commands from the repository root on Linux. Use an isolated profile so the tests leave your songs and progress untouched.

```bash
export GPG_TEST=1
export XDG_DATA_HOME="$(mktemp -d)"
godot-mono --headless --path . -- --library-test
godot-mono --headless --max-fps 100 --path . -- --free-test
godot-mono --headless --path . -- --practice-test
godot-mono --headless --max-fps 100 --path . -- --timing-test
godot-mono --headless --max-fps 100 --path . -- --repeat-test
godot-mono --headless --path . res://scenes/SelfTest.tscn                      # parsers, DSP, round trips
# Queue of 10,001 files, cancellation, 2,000 synthetic conversions and filtering
godot-mono --headless --max-fps 120 --path . -- --converter-test
godot-mono --headless --path . res://scenes/SelfTest.tscn -- "--convert=song.psarc --audio"
godot-mono --headless --path . res://scenes/SelfTest.tscn -- --vst-smoke        # scan & smoke-test a locally installed VST3 plugin
# With a desktop session, omit --headless and append --vst-editor to exercise the native editor.

# simulated student feeding synthetic guitar audio through the real judge (needs a display; xvfb works)
xvfb-run -a godot-mono --display-driver x11 --rendering-driver opengl3 --path . -- --simaudio --screen=game   # Challenge
xvfb-run -a godot-mono --display-driver x11 --rendering-driver opengl3 --path . -- --simwait  --screen=game   # Learn
# screenshots
xvfb-run -a godot-mono --display-driver x11 --rendering-driver opengl3 --path . -- --screen=game --song=res://songs/03_easy_road_basic_chords.gp5 --event=40 --back=1200 --shot=/tmp/a.png --frames=60
```
`GPG_TEST=1` makes the app use `test_*.json` files so your real progress is untouched.
Other debug flags: `--lang=en|es --dlg=amp|tuner|trainer|settings|options|pause|conv|manager|search|audio --measure=N --mode=0|1|2 --sim --result --preview`.
