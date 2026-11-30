# Create a GitHub release and upload release\ItTalksTTS-Setup.exe (uses git credentials / GitHub Desktop login).
param(
    [string]$Tag = "v0.3.5",
    [string]$Title = "ItTalksTTS 0.3.5",
    [string]$Owner = "DragonDumpling",
    [string]$Repo = "ItTalksTTS"
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$setup = Join-Path $root "release\ItTalksTTS-Setup.exe"
$readme = Join-Path $root "release\README.txt"

if (-not (Test-Path $setup)) {
    throw "Missing $setup. Run .\installer\build.ps1 first."
}

# Feed git credential via a temp file through cmd's input redirection. Piping a
# string from PowerShell 5.1 prepends a UTF-8 BOM that breaks git's parser.
$credTmp = [System.IO.Path]::GetTempFileName()
[System.IO.File]::WriteAllText($credTmp, "protocol=https`nhost=github.com`n`n", (New-Object System.Text.UTF8Encoding($false)))
try {
    $credOut = cmd /c "git credential fill < `"$credTmp`"" 2>$null
}
finally {
    Remove-Item $credTmp -Force -ErrorAction SilentlyContinue
}
$token = ($credOut | Where-Object { $_ -like "password=*" } | ForEach-Object { $_ -replace "^password=", "" })
if (-not $token) { throw "No GitHub token from git credential. Sign in with GitHub Desktop, then retry." }

$headers = @{
    Authorization        = "Bearer $token"
    Accept               = "application/vnd.github+json"
    "X-GitHub-Api-Version" = "2022-11-28"
}

$notes = @"
## What's new in 0.3.5

- **Add To Q opens The Q.** Adding text from The Paste switches to The Q.
- **Closing the app stops speech and the engines.** Exiting no longer leaves the voice, Kokoro, or the preprocessor running. If shutdown stalls, those processes are killed with the app.
- **The queue recovers after a crash.** A row left on Playing comes back as Pending the next time you open the app.
- **Preprocessing no longer leaks memory.** The preprocessor is pinned to llama-cpp-python 0.3.19 so it loads on AVX2 CPUs. Newer builds crashed or abandoned about 1.3 GB on every request. A failed load is reported as Failed and is not retried. If preprocessing was already installed, use Reinstall on the Voice tab to pick up the fixed package.

## What's new in 0.3.4

- **Phonon 31m** is a new local English voice on the Voice tab. Pick **Phonon31m**, run **Setup / Repair** (installs the ptts runtime, no PyTorch, and downloads about 65 MB of weights), then **Start engine**. The default voice is Easton; the list is the English catalog, including UK and character voices. Kokoro stays the default, and each engine keeps its own voice when you switch.
- The setup window names the engine you selected. After a finished install the button reads **Run setup again**.
- **Start engine** stays stopped until that engine is installed, instead of showing Ready when only a Python process has launched.

## What's new in 0.3.3

- **Replay a clip you just heard.** Play selected on a queue row that already
  played uses the saved audio instead of running preprocessing and synthesis
  again. The last five clips are kept; a sixth drops the oldest. Changing voice,
  engine, reference clip, or preprocess settings speaks the row fresh. Clearing
  the queue drops the saved clips.

## What's new in 0.3.2

- **Build stamp in the header.** The compile label now sits in the application header
  next to the update button, so you can see which build you are running without
  hunting in the footer.

## What's new in 0.3.1

- **Smarter speech preprocessing** (when preprocessing is enabled on the Voice tab):
  - **Code blocks are summarized, not read aloud.** Fenced code is replaced with a
    short description (or omitted) so you no longer hear braces, semicolons, and
    statements spoken character by character.
  - **Intelligent pause placement.** The preprocessor reasons about sentence and
    section structure and inserts tiered pauses — a short beat between sentences,
    a longer beat at section/topic shifts and before conclusions — so dense
    assistant messages are easier to absorb.
  - **Fixes for mangled technical terms:** ALL-CAPS constants like ``E2_PERSISTENCE``
    keep their word boundaries instead of being slurred; expanded file paths and
    ``line:line:path`` references are shortened to spoken form; em-dashes become a
    real beat instead of vanishing; arrows are spoken as "to"; short commit hashes
    and ``~/`` config paths are replaced with spoken labels.
- **Update button moved to the header** next to the logo, so an available update is
    visible immediately instead of being tucked away at the bottom of the window.

## What's new in 0.3.0

- **Optional speech preprocessing** — install a small (3B) open-source LLM that runs
  locally and rewrites text before it's spoken. Makes Cursor/Claude output sound more
  natural and shorter, and replaces ear-fatiguing blobs (API keys, hashes, URLs) with
  spoken descriptions. Fully optional, with a tooltip explaining what it does. Voice tab.
- **Word-by-word highlighting** in the Selected text field as each word is spoken. When
  preprocessing is on, timing is baked from per-word syllable counts for accurate
  highlighting; falls back to length-based estimates when off.
- **Per-phase progress in The Q** — the State column now shows an inline progress bar
  with a short label (Pre / TTS / Playing) for the current clip instead of jumping to Playing.
- **Fixed: queue stalled on Pending** — stopping while a clip was synthesizing no longer
  marks the TTS worker as broken, so playback continues to work for later clips.
- **Fixed: selected row unreadable** — selecting a row and clicking Play selected no
  longer turns the row white when the grid loses focus.
- Preserves the original text layout (line breaks, separators) in the Selected text view.

## Install

- Download **ItTalksTTS-Setup.exe** and run the setup
- First launch downloads Kokoro voice models (internet required)
- **Phonon 31m** is optional: pick it on the Voice tab, then run Setup / Repair (about 65 MB; the installer includes Python)
- **F5-TTS** is optional: pick it on the Voice tab, then run Setup / Repair (needs system Python 3.10-3.12)
- **Speech preprocessing** is optional: enable it on the Voice tab, then Install (needs system Python 3.10-3.13; downloads a ~2GB GGUF model on first setup)
- **Cursor:** user hooks install automatically — restart Cursor, use Agent mode in any project
"@

$releaseBody = @{
    tag_name = $Tag
    name     = $Title
    body     = $notes
    draft    = $false
} | ConvertTo-Json -Depth 5

$releaseBytes = [System.Text.Encoding]::UTF8.GetBytes($releaseBody)

$releaseUrl = "https://api.github.com/repos/$Owner/$Repo/releases"
try {
    $release = Invoke-RestMethod -Uri $releaseUrl -Method Post -Headers $headers -Body $releaseBytes -ContentType "application/json; charset=utf-8"
}
catch {
    if ($_.ErrorDetails.Message -match "already_exists") {
        $release = Invoke-RestMethod -Uri "$releaseUrl/tags/$Tag" -Headers $headers
        Write-Host "Release $Tag already exists; uploading assets to it."
    }
    else { throw }
}

function Upload-Asset([string]$path, [string]$label) {
    $name = [Uri]::EscapeDataString([IO.Path]::GetFileName($path))
    $uploadUrl = "https://uploads.github.com/repos/$Owner/$Repo/releases/$($release.id)/assets?name=$name"
    Write-Host "Uploading $label..."
    Invoke-RestMethod -Uri $uploadUrl -Method Post -Headers @{
        Authorization = $headers.Authorization
        Accept        = "application/vnd.github+json"
    } -ContentType "application/octet-stream" -InFile $path | Out-Null
}

Upload-Asset $setup "installer"
$zip = Join-Path $root "release\ItTalksTTS-Windows.zip"
if (Test-Path $zip) { Upload-Asset $zip "zip" }
if (Test-Path $readme) { Upload-Asset $readme "readme" }

Write-Host ""
Write-Host "Published: $($release.html_url)"
Write-Host "Latest:    https://github.com/$Owner/$Repo/releases/latest"
