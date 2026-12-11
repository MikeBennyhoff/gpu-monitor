# GPU Monitor

**What it does:** A small window that shows what your NVIDIA card is doing and which programs use it.  
**Who it is for:** People who run AI models on their own Windows PC.  
**Install:** download the zip from the [Releases page](https://github.com/MikeBennyhoff/gpu-monitor/releases/latest), unzip and run.  
**More:** [Free tools](https://bps-corp.com/Free/Tools). SQL Server audits, monitoring and AI tools: [Bennyhoff Products and Services](https://bps-corp.com).

A small Windows window that shows what your NVIDIA card is doing, and which programs
are using it. Useful when you run AI models on your own PC.

## What it shows

- Temperature (°F), load, memory, power, fan and clock speed.
- The programs using the card, with memory and load for each.
- With [Ollama](https://ollama.com): the loaded models, the request being answered, who
  is calling, and buttons to unload a model.
- With ComfyUI on port 8188: the length of its queue.
- A tray icon with the temperature. Closing the window hides it there.

It shows one card: the one with the most memory. To pick another, set the environment
variable `GPUMONITOR_GPU` to part of its name, for example `4070`.

## Requirements

- Windows 10 or later and an NVIDIA card with its driver (`nvidia-smi` is expected in
  `C:\Windows\System32`).
- The [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it.
- Ollama and ComfyUI are optional.

## Run it

```
dotnet run --project app -c Release
```

Prefer a terminal? `gpu-top.ps1` shows every card:

```powershell
Unblock-File .\gpu-top.ps1   # once, if Windows blocks a downloaded script
.\gpu-top.ps1          # refresh every 2 seconds
.\gpu-top.ps1 -Once    # one snapshot
```

## What it reads and writes

Everything stays on your PC. It reads `nvidia-smi`, Windows performance counters, the
process list (including command lines), the list of network connections to Ollama, and
Ollama and ComfyUI on `127.0.0.1`.

**If you use Claude Code:** when a Claude session calls your local models, the monitor
reads that session's transcript under `%USERPROFILE%\.claude\projects` to find its
title, and keeps token counts in `%LOCALAPPDATA%\GpuMonitor\usage.jsonl`. They appear
in a "Claude sessions today" section, which stays hidden when there is nothing to show.
These counts are estimates.

Another tool can add exact figures in the same folder (or in `GPUMONITOR_DATA`):
append one JSON line per finished call to `usage.jsonl` with `at`, `sessionId`,
`tool`, `model`, `tokensIn` and `tokensOut`, and while a call runs write
`callers\<process id>.json` with `sessionId` and `tool`. Session names work with the
Claude Code builds that run as `claude.exe`.

**Unload** asks Ollama to drop a model from memory. It does not delete anything.

## Limits

- Details of the request being answered come from Ollama's internal model runner, so
  they may be missing with some Ollama versions.

- The program-by-program figures come from Windows counters, matched to the card by how
much memory is in use, so with two similar cards they can be assigned to the wrong one.

## License

[MIT](LICENSE). It comes as it is, with no warranty.
