# media-analysis

A core that analyses folders of video and audio (what is said, what is shown), and the apps built on it.

```
core/                    the analysis core (Python), also the media-analysis command
apps/recording-reports/  Recording Reports, the Windows app that turns recordings into reports
scripts/                 build, install and uninstall scripts shared by the apps
docs/                    ARCHITECTURE.md, DEPLOYMENT.md, DECISIONS.md (what changed and why)
```

The core's **report** workflow turns a folder of recordings into one Markdown report. It transcribes
the speech, works out what kind of recording it is (meeting, technical discussion, lecture, interview, language
practice, casual chat, or your own template), picks the moments where the picture matters, and writes a report that
embeds those frames as evidence.

```
<output>/
  report.md                        # the report, built from the matching template
  report.pdf                       # the same report as one file to share, with its frames embedded
  reference/
    frames/<file>_<hh-mm-ss>.jpg   # only the frames the report uses
    text/<file>_<hh-mm-ss>.md      # text read from each of those frames
  .cache/                          # working data (transcript, scan, ...) so reruns skip finished work, plus
                                   #   how-made.md (engine, Claude model, settings, reused steps) and
                                   #   transcript-corrections.md (with --correct-transcript)
```

## How it works

1. **Transcribe** locally with faster-whisper (English, Vietnamese or mixed), or in the cloud with Azure AI Speech.
   Locally it uses an NVIDIA/CUDA GPU when present, otherwise the CPU. The language is always detected.
   Optionally (on by default in the app) Claude then **corrects** clearly misheard words, such as English terms in
   Vietnamese speech.
2. **Scan** the video locally (no AI): split it into stretches where the picture stays the same, ignoring noise,
   compression artifacts and regions that keep changing (clocks, webcam tiles, people moving).
3. **Classify** with Claude: pick the template that fits, or stop with a reason when none does.
4. **Plan** with Claude: from the transcript and the visual stretches, choose which moments need a frame.
5. **Extract** locally: grab frames in those moments, drop near-duplicates, keep the sharpest.
6. **Read** with Claude: keep only useful frames and read their text.
7. **Report** with Claude, following the template; then assemble the output folder.
8. **PDF**: convert `report.md` to `report.pdf` locally, for sharing.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for how it works.

## Requirements

- Windows/macOS/Linux with Python 3.12+ and [uv](https://docs.astral.sh/uv/)
- ffmpeg on PATH (`winget install Gyan.FFmpeg`), or `MEDIA_ANALYSIS_FFMPEG_DIR` pointing at its `bin` folder
- Microsoft Edge, Chrome or Chromium for `report.pdf` (Edge comes with Windows); without one the report is still
  written, with a warning
- Claude access:
  - **subscription** (default): your own Claude login, reused through the Claude Agent SDK. Log in once with Claude
    Code (`claude` then `/login`), or set `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`. For personal use only.
  - **api**: `ANTHROPIC_API_KEY`, billed per token. Install with `uv sync --extra api` and run with `--backend api`.

The first run downloads the Whisper model (large-v3, about 3 GB), unless `MEDIA_ANALYSIS_MODELS_DIR` points at a
shared copy.

## Recording Reports (Windows app)

Recording Reports (`apps/recording-reports/`) runs in the background with an icon in the tray and watches a **projects folder**: each
subfolder is a project (one recording session). Each project's report goes to `<output folder>\<project name>`.

- **Tray icon** (sound-wave bars): blue = working (an analysis runs or is queued), amber = waiting (a project has
  video/audio but no up-to-date report; not a new project automatic analysis is about to start), grey = idle. A project counts as analysed when its `report.md` is newer than
  all of its media files, so adding a file makes it waiting again. Its menu has *Status* (the window) and *Exit*;
  double-clicking it also opens the window.
- **Projects tab**: every project with its name (yours to change: F2, typing, or right-click → *Rename*; the folder
  itself is never renamed and reports stay in `<output folder>\<folder name>`; clear the name to go back to the folder
  name), its folder, a plain-language status (*Transcribing audio… 45%*, *Writing the report…*,
  *Done*, *Failed: …*, *Stopped by you*, *Not analysed*, *Ignored*), the elapsed time (the total processing time of
  the project's analysis, live while running: time spent in stopped, failed or interrupted runs is added when the
  analysis continues, and starts again from zero for *Analyse again* after a finished analysis or *Analyse from
  scratch*), when it was last analysed, the languages of the speech (*Vietnamese*, *Vietnamese + English*; the
  shares are in its tooltip; filled in by analyses from 2026-10-26 on), the recording length (total of the videos, or of the audio when there is no
  video; Meeting Recorder's microphone and system audio count once), and the number of media files. Lengths are kept in
  `durations.json` in the data folder, so a file is only measured again when it changes. Right-click a project for its
  actions (*Analyse* / *Analyse again*, *Analyse from scratch...* (clears everything kept from earlier runs and redoes
  every step), *Stop analysis* or *Remove from queue*, *Ignore* / *Unignore*), then what to
  open (*View logs*, *Open report*, *How it was made*, *Open project folder*, *Open output folder*) and, after a general report, *Add the
  suggested template*; last, *Delete project...*, which moves the project folder (and, unless you untick it, its
  output folder) to the Recycle Bin. Select several projects (Ctrl/Shift-click) to delete them together from the
  right-click menu or with the Delete key. Double-click opens the report, if there is one. One analysis runs at a time; others
  queue. Stopping is cheap: analysing again continues from the cache. An ignored project no longer counts as waiting
  and is never started automatically. Filter, search, and *Analyse all not analysed* sit above the grid.
- **Logs**: each analysis is logged from its first line to `%LOCALAPPDATA%\VanDang\RecordingReports\data\logs`, ending with a
  performance summary (time per step, cached or not, transcription speed, Claude calls and tokens per step). Each
  Claude call is logged with its time and tokens (input, from cache, output, and the cost at API rates as reported by
  Claude Code; with the subscription that cost is only an estimate). The log window follows a running analysis live
  and has a readable and a full view.
- **Run statistics**: every analysis that finishes or fails appends one JSON line to
  `%LOCALAPPDATA%\VanDang\RecordingReports\data\stats\runs.jsonl` (see [Run statistics](#run-statistics)). An analysis
  you stop isn't recorded.
- **Config tab**: projects and output folders, *Analyse new projects automatically*, the transcription engine (Local
  Whisper with its model, or Azure AI Speech with its endpoint, key, *Test connection*, firewall help and a
  technical terms list; the key is stored encrypted for your Windows account), Claude profile (which Claude Code login and subscription analyses use; logged in each analysis), VS Code profile (which one *Open report* uses, so its terminal is on the same Claude account), Claude
  thinking effort, the maximum number of key moments and *Correct misheard words in the transcript first* (stored in `%LOCALAPPDATA%\VanDang\RecordingReports\data\settings.json`).
- **Templates tab**: built-in and your own templates (`%LOCALAPPDATA%\VanDang\RecordingReports\data\templates`), with *New*, *Open* and
  *Copy to my templates*.
- **Automatic analysis** (off by default): projects added after you turn it on are queued once their files have
  stopped changing for 2 minutes (shown as *New: starts once its files stop changing*). Existing projects are left
  alone, and a failed or stopped analysis isn't retried automatically.
- **About tab**: when the installed build was made, where the app, the engine, settings and logs are.
- **Needs attention**: a failed analysis or a broken install turns the icon into a warning and shows a banner in the
  window until you dismiss it.

The app starts at sign-in. If it was closed while analysing (an install, signing out, a crash, or *Exit*), it
continues that analysis when it starts again, followed by the projects that were queued; only *Stop analysis* (or
*Remove from queue*) drops a project. With automatic analysis on, projects added while the app was closed are picked
up as well. It counts as **busy** while an analysis runs or is queued: an install then leaves it
running and asks to be run again later. Results (outcome,
elapsed time, log) are kept in `%LOCALAPPDATA%\VanDang\RecordingReports\data\history.json`, so they survive restarts.

### Meeting Recorder folders

A folder with Meeting Recorder's layout (`video.mp4`, `audio-mic.wav`, `audio-system.wav`) is one session: the two
transcripts are merged into one conversation on a shared timeline, labelled *Me* (microphone) and *Others* (computer
audio), and frames come from the video. If the video has sound too, it is only their mix and isn't transcribed. With
Meeting Recorder's `recording.json` in the folder, silent files are skipped, files that started later are lined up on
the shared timeline, and a recording where only one side of the call was captured says so in the report. *Me* is the
recording computer's microphone, which in a meeting room includes everyone in the room.

## Installing on Windows

Follows the [App deployment standard v2.3](https://github.com/dgtvan/local-app-deployment-strategy), with the core's
Python, libraries, ffmpeg and Whisper model kept outside the install so builds share them; see
[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md).

```
apps\recording-reports\deploy.cmd      # build, uninstall, install: installs and starts the app, puts `media-analysis` on PATH
apps\recording-reports\uninstall.cmd   # removes the app; settings, templates, logs and reports are kept
media-analysis report <input-folder> <output-folder>
```

## Usage

From `core/`:

```
uv sync
uv run media-analysis doctor --check-claude
uv run media-analysis report <input-folder> <output-folder>
```

`run` still works as another name for `report`.

Useful options:

| Option | Meaning |
|---|---|
| `--template <id>` | Skip detection and use this template |
| `--force <stage>` | Redo a stage and everything after it (`transcribe`, `scan`, `classify`, `plan`, `extract`, `read`, `report`, `assemble`, `pdf`) |
| `--whisper-model <name>` | e.g. `large-v3-turbo` (faster on CPU, a bit less accurate) |
| `--transcriber local\|azure-speech` | Transcribe on this computer (default) or with Azure AI Speech fast transcription; the key goes in the `MEDIA_ANALYSIS_AZURE_KEY` environment variable, technical terms in `transcription-terms.txt` in the data folder |
| `--azure-endpoint <url>` | The resource's AI services endpoint, e.g. `https://<name>.services.ai.azure.com/` (`<name>.cognitiveservices.azure.com` works too; the regional `stt.speech.microsoft.com` one doesn't). `media-analysis check-transcription` tests it |
| `--language en\|vi` | Force one language; by default it is detected and mixed speech is allowed (the app always detects) |
| `--max-frames <n>` | Maximum moments to capture (default 30) |
| `--correct-transcript` | Have Claude fix clearly misheard words in the transcript before the report (listed in `.cache/transcript-corrections.md`) |
| `--claude-model <id>` | Claude model (default: your account's default model, as in Claude Code) |
| `--effort <level>` | Claude thinking effort: `low`, `medium`, `high`, `xhigh`, `max` (default: the model's default) |
| `--claude-profile <dir>` | Claude Code config folder whose login to use, e.g. `~/.claude-work` (default: Claude Code's default, `~/.claude`) |
| `--json` | Print progress as JSON Lines on stdout (for scripts and other programs) |
| `--clean-cache` | Delete `.cache/` after a successful run |
| `--fresh` | Delete `.cache/` from earlier runs first, so every stage runs again (the app's *Analyse from scratch*) |

## Following progress

The console view shows each step with a live status line: a progress bar for transcription, scanning and frame
extraction, and what Claude is doing during the Claude steps (`thinking`, `writing, 1,240 chars`).

Programs can follow a run in two ways:

- **CLI:** `--json` prints one JSON object per line: `stage_started`, `progress` (`completed`/`total`), `activity`,
  `warning`, `stage_done` / `stage_skipped`, `summary` (time and Claude tokens per stage; also after a failure), and finally
  `finished` (with `generic: true` when no template fit) or `error`.
- **Python:** pass a callback that receives `Event` objects:

  ```python
  from media_analysis.engine.settings import Settings
  from media_analysis.workflows.report.workflow import ReportOptions, ReportWorkflow

  result = ReportWorkflow(Settings(), sink=lambda e: print(e.to_dict())).run(ReportOptions(input_dir=..., output_dir=...))
  ```

Rough timing on CPU: about 1.2× the audio length with large-v3, 0.8× with large-v3-turbo; the Claude steps add a few
minutes.

## Run statistics

Each run appends one JSON object per line to `<data folder>/stats/runs.jsonl` (the app's data folder; set
`MEDIA_ANALYSIS_HOME` to change it), also from the command line. Fields (`schema` 1):

| Field | Meaning |
|---|---|
| `run_id`, `started`, `finished` | Unique id; UTC times |
| `outcome`, `error` | `succeeded` or `failed`, and the error message |
| `app_version` | Core version |
| `workflow` | The workflow that ran (`report`) |
| `project` | `name` (folder), `display_name` (the name in the app), `input_dir`, `output_dir` |
| `fresh`, `force_from` | Whether the run started from scratch (`--fresh`), or the stage `--force` redid from |
| `log_file` | The run's log (the app's log for this analysis; null from the command line unless `--log-file` is given) |
| `media` | `files` (name, `fingerprint`, seconds, has_video, has_audio, speaker), `video_seconds`, `audio_seconds`. The fingerprint (size + first and last 8 MB) identifies a file even after it is moved or renamed |
| `template` | `id`, `generic`, `forced`, `confidence` (null when the run failed before classifying) |
| `evidence_count` | Moments captured (null on failure) |
| `settings` | backend, model, effort, claude_profile, transcriber (`local` or `azure-speech`), whisper_model and device (local only), language, resource_use (as the app describes it at the start), max_frames |
| `total_seconds`, `transcribe_speed` | Run time; audio seconds per second of transcription |
| `claude` | `calls`, `seconds`, `models` (the models that answered), `input_tokens`, `cache_read_tokens`, `cache_write_tokens`, `output_tokens`, `cost_usd` |
| `stages` | Per stage: `stage`, `result` (ran/cached/skipped/failed), `seconds`, `message`, `claude_calls`, `claude_usage`, `made_with` (what did its work in this run, e.g. the transcriber and its settings, the Claude models), `reused` (how results taken from the cache were made, and when) |

```python
import os
import pandas as pd

runs = pd.read_json(os.path.expandvars(r"%LOCALAPPDATA%\VanDang\RecordingReports\data\stats\runs.jsonl"), lines=True)
stages = pd.json_normalize(runs.to_dict("records"), "stages", ["run_id", ["project", "name"]])
```

## Templates

```
uv run media-analysis templates list
uv run media-analysis templates new sales-call      # creates %LOCALAPPDATA%\VanDang\RecordingReports\data\templates\sales-call.md
```

A template is a Markdown file with YAML front matter (`id`, `name`, `description`, `signals`, `evidence`, `sections`)
followed by instructions for the report writer. Every report starts with a Conclusion (outcome, what was agreed,
actions with who and when, what is still open); a template's `sections` are the details that follow it. User templates override built-ins with the same id; `--templates-dir`
adds more folders.

When no template fits, the report uses the built-in `generic` template and ends with a **Template fit** section: why
no template fits, the closest templates, key points on what doesn't match, and a suggested new template. A
ready-to-edit copy of it is written to `reference/suggested-template.md`; put it in your templates folder (or widen
one of the closest templates) and analyse again. The transcript and scan are reused from the cache.

## Development

```
uv run --project core pytest
uv run --project core python core/tests/fixtures/make_sample.py <folder>    # synthetic test video (Windows text-to-speech)
dotnet test apps/recording-reports
```
