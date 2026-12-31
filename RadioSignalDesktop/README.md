# RadioSignalDesktop

RadioSignal in a Windows app window instead of a browser tab. It is only a wrapper: every page and feature is in
[`RadioSignalUI`](../RadioSignalUI/README.md), which this shows in WebView2 (the Edge browser control). To change what
the app does, change that project.

## Run it

```powershell
dotnet run --project RadioSignalDesktop
```

This builds `RadioSignalUI` too. It needs Windows and the WebView2 runtime, which Windows 11 includes.

At startup it looks for a RadioSignal server on HTTPS port 7028:

- **One is running**, such as a Visual Studio session with the `https` profile: it uses that one, and leaves it running
  when you close the app.
- **None is running**: it starts `RadioSignalUI.exe` in the background, and stops it when the last window closes.

Links that open a new tab in a browser open a new window here. Links to other sites open in your default browser.

## Options

| Option | Default | What it does |
|---|---|---|
| `--port` | 5206 | The HTTP port of a server it starts |
| `--https-port` | 7028 | The HTTPS port it looks for a server on, and shows |
| `--host` | `[::]` | Where a server it starts listens: every network address of this PC. `localhost` keeps it to this PC |
| `--server-exe` | found by itself | The `RadioSignalUI.exe` to start |

With `dotnet run`, put them after `--`.

**There is no sign-in.** With the default `--host`, anyone on your network who can reach this PC can use everything,
transmitting included. Use `--host localhost` if you don't need it from other devices; probes that connect to this PC do.

## Files

Your captures and other saved work are where `RadioSignalUI` keeps them. This app adds only
`%LOCALAPPDATA%\RadioSignal\Desktop`: `server.log`, the output of the last server it started, and `WebView2`, the
browser profile.
