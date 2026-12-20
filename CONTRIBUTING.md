# Contributing to CS2 Clipper

## Prerequisites
- **Windows 10/11 (x64)**
- **.NET 10 SDK**
- **Visual Studio Build Tools (C++ Desktop workload)** for Native AOT publishing

## Local Development
```powershell
# Run all unit & regression tests (close any running cs2.exe first)
dotnet test CS2Clipper.sln --nologo -v minimal

# Run app in Debug mode
dotnet run --project src/CS2Clipper.App

# Publish standalone Native AOT binary
dotnet publish src/CS2Clipper.App/CS2Clipper.App.csproj -c Release -r win-x64 -p:PublishAot=true --nologo -o dist/CS2Clipper

# Verify compiled AOT binary end-to-end against a local .dem file
.\dist\CS2Clipper\CS2Clipper.exe --selftest-demo path\to\match.dem
```

## Guidelines
- Keep **Native AOT compatibility** (`0` `IL2026`/`IL3050` warnings): register all JSON types in `CoreJsonContext.cs` and avoid reflection-based DI/serialization.
- Keep the frontend **zero build-step & 100% offline**: edit files under `src/CS2Clipper.App/wwwroot/js/` directly, and verify syntax with `node --check`.
- Never alter `window.chrome.webview` IPC message schemas without updating both `IpcBridge.cs` and its JS caller.
- Never commit API keys, Steam tokens, `.dem` replays, rendered `.mp4` files, or local machine paths.
