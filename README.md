# Glide for Windows

An assistant that controls your PC. Say "Jarvis, open Notepad and write a shopping list", or press **Ctrl+Alt+Space** and type it. Glide reads the window in front, asks Claude what to do, and moves the mouse and types for you.

This is an unofficial Windows port of [Glide](https://github.com/kendrekaran/glide), a macOS app, including the "Jarvis" voice customisations from [glide-share](https://github.com/Benzom666/glide-share). The macOS code was Swift and tied to Apple's frameworks, so this is a rewrite in C# that keeps Glide's command language, prompts, safety rules and settings names.

> **This is an early port. It has never been used by a person on a real Windows PC.** Read [What was and wasn't tested](#what-was-and-wasnt-tested) first.

## Set it up

You need Windows 10 (1809 or later) or Windows 11, 64-bit, and your own Claude account that works with Claude Code.

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Git](https://git-scm.com/download/win).
2. Install [Claude Code](https://code.claude.com/docs/en/setup), run `claude` once in a terminal, and sign in. Glide uses that sign-in and never sees or stores a key.
3. In PowerShell:
   ```powershell
   git clone https://github.com/Benzom666/glide-windows
   cd glide-windows
   dotnet publish src/Glide.App -c Release -r win-x64 --self-contained -o publish
   .\publish\Glide.exe
   ```
   There is no ready-made download. If you copy the exe to another PC, SmartScreen will warn that it isn't signed.
4. Press Ctrl+Alt+Space and try "open Notepad and write a haiku".

**Stop it at any time** with **Ctrl+Alt+Backspace**, Esc in the bar, or "Jarvis, stop".

### The Jarvis voice

1. Click Glide's icon next to the clock, then **Settings**, and tick **Listen for "Jarvis"**. Glide asks before it downloads about 650 MB of speech models.
2. Allow the microphone in Windows: Settings > Privacy & security > Microphone > *Let desktop apps access your microphone*.
3. Optional: say "Jarvis, learn my voice" so it only obeys you.
4. Optional, to talk without saying the name each time: install [Ollama](https://ollama.com/download/windows), run `ollama pull llama3.2:3b`, and tick **Also act without the name**.

### The shared Jarvis settings

**Settings > Import…** and choose `settings/jarvis-settings.json` to get the same persona and behaviour as the Mac setup. Know what you are turning on:

- **Auto-approve is on** in that file: Glide deletes, sends and pays without asking. The import offers to turn it off, which is the safer choice.
- **Open listening is on**: it can act on something it overhears.
- **Pausing when you use the mouse or keyboard is off.**
- It uses the `opus` model, which uses up your Claude limits faster than the default, `haiku`.

Without the import, Glide asks before risky steps, needs the name, and pauses when you touch the mouse buttons or keyboard.

## What replaced the macOS parts

| macOS | Windows |
|---|---|
| Accessibility API (reads windows) | UI Automation |
| ScreenCaptureKit | GDI screen capture; Glide's own windows are excluded with `SetWindowDisplayAffinity` |
| CGEvent mouse and keyboard | `SendInput` |
| NSWorkspace (opens apps) | Start menu list, `ShellExecute` |
| Carbon hotkey, event taps | `RegisterHotKey`, low-level hooks |
| SwiftUI/AppKit bar, overlay, menu bar icon, settings | WPF, and an icon next to the clock |
| Apple speech recognition | Parakeet TDT 0.6B v2 through sherpa-onnx, on your PC |
| Kokoro voice (Core ML) | the same Kokoro voice, "George", through sherpa-onnx; Windows' own voice as a fallback |
| Voiceprint (Core ML) | a CAM++ model through sherpa-onnx |
| Apple's on-device model ("is that for me?") | a small model in Ollama; without it, the name is required |
| AVAudioEngine | WASAPI through NAudio |
| UserDefaults | `%APPDATA%\Glide\settings.json` |
| Keychain | not needed: only Claude Code is supported, and it keeps its own sign-in |

**Left out of the port:** other model providers (OpenAI, MiniMax and similar) and OpenCode, the standby Claude process, the onboarding window, and the benchmark and debug tools.

## What was and wasn't tested

**Tested automatically on Windows** (GitHub's Windows Server machines; see the Actions tab):

- Everything compiles, the unit tests pass, and the published app starts and keeps running.
- A self-test on a real desktop, with a script in place of Claude: opens Notepad, reads its controls and text, clicks, types (including accents, Chinese and emoji), uses shortcuts, takes a screenshot, and draws on the screen without the drawing showing up in screenshots.
- It asks before pressing Enter on a "Permanently delete this file?" box.
- The speech models download, and speech recognition, the Jarvis voice and the voiceprint comparison work on a **synthetic** voice fed in as data, not through a microphone.

**Tested only on a Mac**, where the shared code also runs:

- One short task with the real Claude Code, on a pretend desktop.
- The "is that for me?" check with Ollama and `llama3.2:3b`: 11 of 11 sample sentences right.

**Not tested on Windows at all:**

- A person using it on their own PC, including Windows 10 and Windows 11 themselves.
- Claude Code together with this app on Windows: finding `claude`, signing in, and a whole real task.
- Microphones, speakers, headsets and Bluetooth, and how well it hears people, accents or noisy rooms.
- Telling real voices apart. The threshold comes from the Mac version, which uses a different build of the model, so it may accept or refuse the wrong person.
- Ollama on Windows, and therefore talking without the name.
- Pressing the shortcuts by hand, pausing when you touch the mouse or keyboard, the settings window, importing settings, and starting with Windows.
- Browsers, Office, chat apps and Store apps. Only Notepad and a message box were driven.
- Several monitors, display scaling other than 100%, other keyboard layouts and Windows on Arm.

Try it first with auto-approve off, and with nothing important open.

## Known limits

- Windows doesn't let a normal program control apps that run as administrator, permission (UAC) prompts or the lock screen. Glide reports that input was blocked.
- Some apps, such as games and some Electron apps, expose few or no controls. Glide then works from the screenshot alone.
- Speech recognition is English only.

## Privacy

- Your requests, the text of the window in front and, when needed, a screenshot of that monitor go to Claude through your own Claude Code account.
- Microphone sound, your voiceprint and the "is that for me?" check stay on your PC. Sound is never saved. The voiceprint is in `%LOCALAPPDATA%\Glide\voiceprint.json`; delete it with **Settings > Forget my voice**.
- This repo contains no keys, sign-ins, logs, recordings or voiceprints. The tests use a synthetic voice.

## Development

```powershell
dotnet build Glide.slnx
dotnet test tests/Glide.Tests
.\publish\Glide.exe --self-test report.txt   # drives Notepad: hands off the PC meanwhile
```

Optional tests run when these are set: `GLIDE_MODELS` (a folder for the speech models), `GLIDE_OLLAMA` (`http://127.0.0.1:11434`), `GLIDE_CLAUDE=1` (one short request on your account).

`src/Glide.Core` holds the platform-neutral logic, `src/Glide.Voice` the speech code, and `src/Glide.App` everything specific to Windows.

## Licence

MIT, as the original: see [LICENSE](LICENSE). Keep that file with any copy.

Not in this repo, but used by it: sherpa-onnx (Apache-2.0), NAudio (MIT), Silero VAD (MIT), Kokoro (Apache-2.0), Parakeet TDT 0.6B v2 by NVIDIA (CC-BY-4.0, needs attribution) and the 3D-Speaker CAM++ model (see its project for terms). sherpa-onnx's Windows library includes espeak-ng, which is GPL-3.0. That doesn't affect this source code, but check the GPL's terms before you hand out a **built** copy of Glide.
