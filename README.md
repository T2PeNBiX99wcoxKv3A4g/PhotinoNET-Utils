# Photino.NET Utils

Shared plumbing for Photino.NET desktop apps — the pieces Photino itself does not provide. It is a
plain class library (`net11.0`) on NuGet (`Photino.NET.Utils`) plus a front-end npm package
(`@t2penbix99wcoxkv3a4g/photino-net-utils`).

Anything the native layer owns lives in `Photino.NET` now — the tray icon, notifications, shell
links, global hot keys, and dragging or resizing a frameless window. This library keeps the host
side around them: the local server, the bridge, settings, localization, paths and the platform
helpers the managed side still needs.

## Contents

| Area                      | What it provides                                                                                                                                                                                                                                                                                                                               |
|---------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Logging`                 | Serilog console + rolling file log, console mirroring, unhandled-exception hooks                                                                                                                                                                                                                                                               |
| `Hosting/StaticServer`    | Kestrel static file host on an OS-assigned port (`127.0.0.1:0`), serving `Resources/wwwroot` from embedded resources with disk overrides                                                                                                                                                                                                       |
| `Hosting/WebViewCache`    | Drops the web view's data folder when a different build filled it, so an upgrade cannot keep serving the old interface from the cache                                                                                                                                                                                                          |
| `Hosting/WebViewEvents`   | Queues events until the page reports `app.ready`, and answers the standard `window.*` commands from the bridge                                                                                                                                                                                                                                 |
| `Hosting/DataBlock`       | Binary table blocks for list pages, paged by row count, plus `BinaryContent` for images and files with ETag, cache and range headers                                                                                                                                                                                                           |
| `Hosting/Listing`         | One paged, sorted folder listing served as a binary block (or as text), cached per folder so a scroll does not walk the disk again                                                                                                                                                                                                             |
| `Interop`                 | `ITrayIcon` / `TrayIconFactory` over `PhotinoTray`, plus the Win32 P/Invoke set the host helpers share (its tray-era members are obsolete)                                                                                                                                                                                                     |
| `Platform`                | Linux GTK helpers (hide/show/transparency/clipboard/log routing), Linux diagnostics, Hyprland geometry, global hot keys, `StartMenuShortcut`, file links, file visibility and `SystemLauncher` for handing a URL or folder to the system                                                                                                       |
| `Services/SingleInstance` | Lock-file single-instance guard plus named-pipe argument forwarding                                                                                                                                                                                                                                                                            |
| `Data/SqliteDatabase`     | SQLite access with readers that never wait, one writer per database file, busy retry for another process and no separate lock file                                                                                                                                                                                                             |
| `Services/SettingsStore`  | `ISettingsStore<T>`, JSON/TOML stores and `SettingsServiceBase<TSelf,T,TPayload>`: attribute comments, defaults, atomic writes, `settings.get` / `save` / `reset` / `defaults` and a one-time legacy move                                                                                                                                      |
| `Settings` / `Messaging`  | `[SettingsModel]` / `[Setting]` metadata and the `[NativeMessage]` dispatcher generator                                                                                                                                                                                                                                                        |
| `CodeGen`                 | Small CLI that turns a `[SettingsModel]` file into a TypeScript interface and JSON schema                                                                                                                                                                                                                                                      |
| `Services/StartupService` | Answers `app.startup` / `app.setStartup` and keeps the platform autostart entry in step                                                                                                                                                                                                                                                        |
| `Services/AppInfoService` | Answers `app.info` with the app's version, platform, log folder, rounded corners and debug flag                                                                                                                                                                                                                                                |
| `AppIcon`                 | Extracts the platform icon (`icon.ico` / `icon.png`) from embedded resources                                                                                                                                                                                                                                                                   |
| `AppPaths`                | Per-user settings, local data and log folders, created on demand                                                                                                                                                                                                                                                                               |
| `Localization`            | Embedded `<prefix><locale>.jsonc` UI strings, merged over the language and the default locale, answered over the bridge as `i18n.get`                                                                                                                                                                                                          |
| `Notifications`           | Moved to `Photino.NET`: `PhotinoNotifications` shows a native toast with the click an action reports, queues until an application id is known, and debounces per key                                                                                                                                                                           |
| `Updates`                 | `UpdateService`: answers `update.status`, `check`, `download`, `cancel` and `install`, and pushes `update.progress` / `update.changelog`                                                                                                                                                                                                       |
| `Utils`                   | `Result<T>`, `Try`, `[Singleton]` and `SingletonRegistry`                                                                                                                                                                                                                                                         |
| `Extensions`              | Result/exception/string/object helpers                                                                                                                                                                                                                                                                                                         |
| `UserInterface`           | `@t2penbix99wcoxkv3a4g/photino-net-utils`: the `window.external` bridge, binary data client, settings and system helpers, React localization, window chrome, Markdown and shared front-end scripts |

## Which Photino

This library is built against a **fork** of Photino, not the `Photino.NET` package on nuget.org:

- [`photino.NET`](https://github.com/T2PeNBiX99wcoxKv3A4g/photino.NET) — the managed half.
- [`photino.Native.rs`](https://github.com/T2PeNBiX99wcoxKv3A4g/photino.Native.rs) — the native ABI
  it loads, written in Rust.

The package has none of `PhotinoTray`, `PhotinoNotifications`, `PhotinoShortcut`, `PhotinoHotkey`,
`PhotinoWindow.StartResizing` or a Linux `WindowHandle`, so this library does not compile against it,
and an app cannot mix the two — both are the same `Photino.NET` assembly.

The native half comes with the managed package: `Photino.NET.Rs` depends on the
`Photino.Native.Rs` release that carries the same ABI, and that package is what puts the library
beside the executable. An app therefore loads the native code the managed side was built against.
The stock `Photino.Native` package does not have the tray, the hot keys or the shell links.

## Consuming

`Photino.NET.Utils` is consumed as a NuGet package from GitHub Packages. The package contains
everything a consumer needs:

- `lib/net11.0/PhotinoNETUtils.dll` — the managed library
- `analyzers/dotnet/cs/PhotinoNETUtils.Generators.dll` — the source generators and analyzers,
  picked up automatically by `PackageReference`
- `tools/net11.0/any/PhotinoNETUtils.CodeGen.dll` (with its `.deps.json` and `.runtimeconfig.json`)
  — the TypeScript settings/localization CLI, run through `dotnet`

Apps reference the package instead of vendoring DLLs, generators or CodeGen executables:

```xml
<ItemGroup>
    <PackageReference Include="Photino.NET.Utils" Version="0.55.2" GeneratePathProperty="true" />
</ItemGroup>
```

`GeneratePathProperty` defines `$(PkgPhotino_NET_Utils)` pointing at the restored package folder,
which is where the MSBuild targets find the CodeGen DLL:

```xml
<PropertyGroup>
    <SettingsCodeGenPath>$(PkgPhotino_NET_Utils)/tools/net11.0/any/PhotinoNETUtils.CodeGen.dll</SettingsCodeGenPath>
</PropertyGroup>

<!-- The translation keys are not a build product; the file is read directly. -->
<Target Name="GenerateLocalizationKeys" BeforeTargets="BeforeBuild"
        Condition="Exists('$(SettingsCodeGenPath)')"
        Inputs="$(MSBuildProjectDirectory)/Resources/i18n/en.jsonc;$(SettingsCodeGenPath)"
        Outputs="$(MSBuildProjectDirectory)/UserInterface/src/api/i18n.generated.ts">
    <Exec Command="dotnet &quot;$(SettingsCodeGenPath)&quot; --i18n &quot;$(MSBuildProjectDirectory)/Resources/i18n/en.jsonc&quot; --i18n-out &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/i18n.generated.ts&quot;"/>
</Target>

<!-- The settings come from the compiled model, so the interface cannot disagree with the app. -->
<Target Name="GenerateSettingsTypes" AfterTargets="CoreCompile"
        Condition="Exists('$(SettingsCodeGenPath)')"
        Inputs="@(IntermediateAssembly);$(SettingsCodeGenPath)"
        Outputs="$(MSBuildProjectDirectory)/UserInterface/src/api/settings.generated.ts;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.schema.json">
    <Exec Command="dotnet &quot;$(SettingsCodeGenPath)&quot; --assembly &quot;@(IntermediateAssembly)&quot; --out &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.generated.ts&quot; --schema &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.schema.json&quot;"/>
</Target>
```

The forward slashes in `SettingsCodeGenPath` work on both Windows and Linux MSBuild. Run
`dotnet restore` (or a build) before invoking the front-end scripts: they also locate the CodeGen
DLL in the NuGet package cache.

The front-end package is consumed from GitHub Packages through the app's
`UserInterface/package.json`, with a normal semver range rather than a local tarball:

```json
{
  "dependencies": {
    "@t2penbix99wcoxkv3a4g/photino-net-utils": "^0.55.2"
  }
}
```

The npm package carries the bridge and the shared front-end scripts (`generate-code.mjs`,
`generate-attributions.mjs`, `copy-build.mjs` and the shared `nuget.mjs` resolver). The scripts
resolve the installed `Photino.NET.Utils` package from the NuGet global-packages cache (respecting
`NUGET_PACKAGES`, `obj/project.assets.json`, `dotnet nuget locals global-packages` and
`~/.nuget/packages`) and execute `PhotinoNETUtils.CodeGen.dll` with `dotnet`. No vendored
assemblies, manual analyzer entries or copied CodeGen executables are used.

A `PackageReference` flows the library's NuGet dependencies and analyzers. The app still
configures:

- `Photino.NET.Rs` / `Photino.Native.Rs` — the fork's packages from GitHub Packages ([managed
  fork](https://github.com/T2PeNBiX99wcoxKv3A4g/photino.NET),
  [native fork](https://github.com/T2PeNBiX99wcoxKv3A4g/photino.Native.rs)); the tray,
  notifications, shell links and hot keys live there. `Photino.NET.Utils` depends on
  `Photino.NET.Rs`, which brings the matching native runtime, and apps that pin versions reference
  the two packages explicitly.
- `<GenerateEmbeddedFilesManifest>true</GenerateEmbeddedFilesManifest>`
- `<AdditionalFiles Include="Resources\i18n\*.jsonc" />` for the localization generator and
  analyzers (see [Analyzers](#analyzers))
- `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (Kestrel); `Serilog`,
  `Serilog.Sinks.Console`, `Serilog.Sinks.File` if the app calls `Logging.Initialize`; and direct
  references to `Microsoft.Data.Sqlite` or `Tomlyn` if the app uses `SqliteDatabase` or
  `TomlSettingsStore` itself.

The generators and analyzers for `[SettingsModel]`, `[NativeMessage]`, `[Singleton]`,
`[SettingsPayload]` and localization arrive automatically with the package; nothing else needs to
be added to the project.

## Usage

### Static server

```csharp
using PhotinoNetUtils.Hosting;

using var server = StaticServer.Start(DataDirectory);
var appUrl = $"{server.BaseUrl}/index.html?v={buildToken}";
```

The content root is owned by the app, so Kestrel never writes `wwwroot` next to the executable.
Embedded files are read from the entry assembly under `Resources/wwwroot`.

### Scheme server

`SchemeServer` answers the app's own scheme without a port or a token in the address:

```csharp
manager.Scheme = SchemeServer.Create(DataDirectory, typeof(AppServer).Assembly)
    .ForwardData(server);

window.RegisterResourceHandler("yafm", (sender, requestId, method, url, headers, body) =>
    manager.Scheme!.Handle(sender, requestId, method, url, headers, body));
```

A call to `/rpc/<type>` and a forward to `/data/…` run on a worker thread and answer through
`PhotinoWindow.ReplyResource`, so a slow handler never holds the thread the page asked on. A file on
disk is returned as a path and streamed by the native layer, a data response larger than 4 MB is
spooled to a temporary file first, and spool files older than an hour are swept when the directory
is next used. Static files carry an `ETag` and `Last-Modified` and answer matching conditional
requests with `304 Not Modified`; fingerprinted files under `assets/` stay immutable.

### Debug transport

A debug build loads the page from the Vite dev server, so the data routes are reached over http.
Point the dev server at the local server and hand the page a path instead of a URL:

```ts
// vite.config.ts
server: {
    proxy: {"/data": "http://127.0.0.1:3101"},
},
```

```csharp
var server = StaticServer.Start(
    DataDirectory, assembly, "Resources/wwwroot", MapRoutes,
#if DEBUG
    [],                                  // no extra origin: the proxy makes it same-origin
    useUnixSocket: false,
    port: 3101,                          // what the proxy above points at
    relativeDataUrl: true                // "/data/<token>", resolved against the page
#else
    [],
    useUnixSocket: true
#endif
);
```

The page then fetches `/data/<token>/…` on its own origin in both builds: no CORS, no preflight, and
a request shows up in the devtools network tab instead of an opaque bridge call. A fixed port is the
one thing that can collide, so a second instance fails with `Port <n> is already in use` rather than
a bare socket error; move it with whatever variable your app reads and point the proxy at the same
value. Calls still travel over the web-message bridge in a debug build, because that is also the
channel the host pushes events on; a release build answers them on the scheme.

### Web view cache and events

```csharp
using PhotinoNetUtils;
using PhotinoNetUtils.Hosting;

var webViewData = WebViewCache.Prepare(
    AppPaths.DataDirectory("MyApp"),
    BuildInfo.BuildTokenFor(typeof(Program).Assembly));

var window = new PhotinoWindow()
    .SetTemporaryFilesPath(webViewData);

// After the native window is created, before WaitForClose/Run:
WebViewEvents.Attach(window);
WebViewEvents.Ready += OnFirstRender;

// From any thread, even before the window exists:
WebViewEvents.Notify("auth.changed", payload);
```

`WebViewCache.Prepare` returns the folder to give `SetTemporaryFilesPath`; when the build token
changes it deletes the previous contents first. The same folder is what
`PhotinoWindow.Prewarm` names before any window exists, so the browser starts while the rest of the
app is still initialising. Those prewarm options have to match the window exactly — profile,
`BrowserArguments`, `WebView2RuntimePath` and the scheme list — because the environment is keyed by
them and a mismatch starts a second one. One prewarm covers every window that shares the profile.

`WebViewEvents` holds the newest event of each type
until the page sends `app.ready`, then pushes them, and answers `window.minimize`,
`window.toggleMaximize`, `window.close`, `window.drag` and `window.resize` for the bridge's
`useWindowControls`, `useWindowDrag` and `ResizeHandles`. The app keeps its own close-to-tray policy.
Register `WindowStatePayload` and `WindowResizeRequest` in the app's `JsonSerializerContext`.

### Tray icon

```csharp
using PhotinoNetUtils.Interop;

using var tray = TrayIconFactory.CreateStandard(
    Constants.Name,
    Constants.WindowTitle,
    iconPath,
    "Open",
    "Settings",
    "Exit",
    ShowMainWindow,
    ShowSettings,
    Exit);

TrayIconFactory.StartWhenReady(tray, windowManager.RunOnMainWindow, started => closeToTray = started);
```

On Linux the icon is created with the window, because the native layer needs that window's message
queue. `StartWhenReady` therefore only runs `Start` on the window's own thread; `IsToolkitReady` is
always true and stays for callers that still poll it.

`CreateStandard` can add a reload action without touching the native tray implementation:

```csharp
TrayIconFactory.CreateStandard(
    appId, title, iconPath, "Open", "Settings", "Exit",
    ShowMainWindow, ShowSettings, Exit,
    onReload: () => _ = recovery.Reload(),
    reloadLabel: "Reload interface");
```

The icon itself is `Photino.NET`'s `PhotinoTray`: `TrayIconFactory` only turns this library's menu
into the ids and callbacks the native side reports, so an app that does not need `ITrayIcon` can call
`PhotinoTray.Show` directly.

### WebView recovery

Attach the shared watchdog to the main window before loading the app URL. A page that never reports
`app.ready` is reloaded a few times; after that the tray action remains available for a manual retry.

```csharp
using PhotinoNetUtils.Services;

var recovery = WebViewRecovery.Attach(window, appUrl);
window.Load(appUrl);
// Dispose recovery when the app exits. Keep it alive while the window is hidden to the tray.
```

The default waits 20 seconds for the first render. Once the page has reported ready it is left alone:
a blank render never navigates away from a page the user is working in, so use the tray's Reload
entry for that. A reload re-navigates the existing Photino window; it does not create another window
or another WebView profile.

### Shortcuts

```csharp
using Photino.NET;
using PhotinoNetUtils.Platform;

// A per-user autostart entry, next to the app's other per-user state. Windows shell links are
// written by the native layer, so no shell-link package is involved.
if (OperatingSystem.IsWindows())
    PhotinoShortcut.Create(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "MyApp.lnk"),
        executable,
        arguments: "",
        workingDirectory: Path.GetDirectoryName(executable)!,
        description: "MyApp",
        appUserModelId: "MyApp");

// Photino drops a Start Menu shortcut for a window that registers for notifications and never
// looks at it again, so keep it pointing at the build that is running now.
if (OperatingSystem.IsWindows())
    StartMenuShortcut.Refresh("MyApp");
```

`PhotinoShortcut` is `Photino.NET`'s wrapper over the native `IShellLink` calls: `Create`,
`ReadTarget` and `ReadAppUserModelId`. It reports false or null on the other platforms, which have
no `.lnk`.

`StartMenuShortcut.Refresh` rewrites the shortcut only when its target or its AppUserModelID differs
from what is expected, and creates it when it is missing. `Adopt` renames the shortcut Photino names
after the executable to the window title. Neither throws: the failure is logged, because they run
while the window is being created.

### Notifications

Notifications live in `Photino.NET` itself, because the native layer is what shows them:

```csharp
using Photino.NET;

// The id Windows attributes them to; the Start Menu shortcut carries the same one. A window does
// not have to exist: set it once at startup, or let Attach read it from the window.
PhotinoNotifications.AppId = "MyApp";

PhotinoNotifications.Notify("Session expired", "Sign in again.", new PhotinoNotificationOptions
{
    Action = "account",              // what a click hands back
    Attribution = "MyApp",           // small line under the text (Windows)
    ImagePath = @"C:\path\icon.png",
    ButtonText = "Open account"      // a button that reports the same action (Windows)
});

PhotinoNotifications.Activated += action => Open(action);
```

A notification raised before an application id is known waits and is delivered as soon as one is
set (or `PhotinoNotifications.Attach(window)` runs), so a background service can announce a startup
failure. Repeats of the same key are suppressed for 15 seconds (`PhotinoNotifications.Debounce`);
`NotifyKeyed` is the overload that takes the key explicitly.

There is no Windows SDK projection to ship any more: the toast, its application id and its
Start Menu shortcut are created by the native library.

### Updates

`UpdateService` is the check, download and install flow for a GitHub release. It reads the version
file and the release download redirect instead of the GitHub API, so neither is limited by the
anonymous rate limit:

```csharp
using PhotinoNetUtils.Updates;

using var updates = new UpdateService(new UpdateOptions(
    Owner: "T2PeNBiX99wcoxKv3A4g",
    Repository: "MyApp",
    AppName: "MyApp",
    CurrentVersion: BuildInfo.VersionOf(typeof(Program).Assembly),
    AssetPattern: "MyApp-{version}-win-x64.msi",
    Shutdown: windowManager.Exit,          // called before the installer runs
    Notify: windowManager.Notify));        // pushes update.* to the interface
```

It answers `update.status`, `update.check`, `update.download`, `update.cancel` and `update.install`,
and pushes `update.progress` and `update.changelog` while it works. The installer is staged in the
temp folder and started by the service, which is why the app has to hand it its own exit path.
Register `UpdateCheckPayload`, `UpdateAckPayload`, `UpdateProgressPayload` and
`UpdateChangelogPayload` in the app's `JsonSerializerContext`.

### Build metadata and autostart

```csharp
using PhotinoNetUtils;
using PhotinoNetUtils.Platform;

var version = BuildInfo.VersionOf(typeof(Program).Assembly);
var platform = BuildInfo.Platform;
var buildToken = BuildInfo.BuildTokenFor(typeof(Program).Assembly);

var startup = new StartupRegistration(
    typeof(Program).Assembly,
    appName: "MyApp",
    fallbackIcon: "web-browser",
    comment: "MyApp URL intermediary",
    linuxWindowClass: "MyApp");

var enabled = startup.IsEnabled;
startup.Refresh();
startup.SetEnabled(true);
```

`StartupRegistration` creates a Windows Startup shortcut or an executable XDG autostart desktop
entry. The comment, fallback icon and Linux window class are app-specific; omit optional values when
they are not needed. `BuildInfo.BuildTokenFor` uses the executable's write time, falling back to the
provided assembly's version when no executable path is available.

The bridge services wrap the common parts of those two:

```csharp
using PhotinoNetUtils.Services;

using var appInfo = new AppInfoService(new AppInfoOptions(
    typeof(Program).Assembly,
    LogDirectory,
    Debug: Constants.IsDebugMode,
    Rounded: () => windowManager.DrawsWindowCorners));

using var startup = new StartupService(new StartupRegistration(
    typeof(Program).Assembly, "MyApp", "web-browser"));
```

`AppInfoService` answers `app.info`, and `StartupService` answers `app.startup` / `app.setStartup`,
refreshing an existing autostart entry on construction so a moved executable is corrected. Register
`AppInfoPayload`, `StartupRequest` and `StartupPayload` in the app's `JsonSerializerContext`.

### App paths and the system launcher

```csharp
using PhotinoNetUtils;
using PhotinoNetUtils.Platform;

var settings = AppPaths.SettingsDirectory(Constants.Name); // %APPDATA%/<name>, settings and user data
var data = AppPaths.DataDirectory(Constants.Name);         // %LOCALAPPDATA%/<name>, caches and content root
var logs = AppPaths.LogDirectory(Constants.Name);          // %APPDATA%/<name>/logs, the one Logging writes to

SystemLauncher.Open(settings);       // the folder, in the file manager
SystemLauncher.Open("https://…");    // the user's default handler, which may be this app
```

`AppPaths` keeps the roaming/local split in one place: settings and logs live under `%APPDATA%` so
they roam with the user, while the static content root, the extracted icon and other disposable
files stay in `%LOCALAPPDATA%`. `Logging.Initialize` uses the same log folder, so an app never has to
guess where its files went.

### Window chrome

An app that hides its native title bar starts the move and the resize itself. `PhotinoWindow` does
both through the native layer on every platform, so there is no per-platform branch to write:

```csharp
// From the web-drawn title bar and the edge handles.
window.StartDragging();
window.StartResizing("bottomright");   // left, right, top, bottom and the four corners
window.SetMaximized(!window.Maximized);
```

On Windows the frame can be kept while only its title bar is dropped, which is what a tiling window
manager needs:

```csharp
window.SetChromeless(chromeless: true, keepFrame: true);
```

`WindowDrag`, `WindowResize`, `LinuxWindow.BeginDrag` / `BeginResize` / `ToggleMaximize` and
`WindowFrame.RemoveTitleBar` are gone (or, for `WindowFrame`, obsolete): Photino drives those paths
itself now. On Linux the compositor does the actual work, which is what makes the move and resize
work under Wayland.

### Resizing on Wayland

`StartResizing` starts a drag, which the user finishes. Changing a window's size from the application
is different: `gtk_window_resize` is only a hint, and a compositor may ignore it — Hyprland does for
a floating window, which then keeps whatever size it was mapped with. Hyprland can do the resize
itself, and its command socket is `hyprctl` without spawning it:

```csharp
// A popup that should be exactly as tall as its content.
if (LinuxHyprland.Resize(window.Title, width, height))
    return;
```

It returns false on any other desktop, so the usual `window.SetSize()` + `window.Center()` path can
stay behind it untouched. The window is centred again as well, since a compositor-side resize grows
it from the top-left corner; that centring is best effort, because Hyprland answers with an `info:`
line for a window it did not move.

The socket is the one `HYPRLAND_INSTANCE_SIGNATURE` names. A process started without the session's
environment — an ssh shell, a user service activated on its own — uses the single socket under
`XDG_RUNTIME_DIR/hypr` instead, or the newest one when a dead instance left its directory behind.
That is why `IsAvailable` is a question of "can Hyprland be reached", not "is this process inside the
session".

The same socket answers questions, so a window that has to appear next to the pointer — which
Wayland hides from clients — can be put there as well:

```csharp
// A button that pops up where the pointer is, e.g. after a copy.
if (LinuxHyprland.MoveNextToCursor(window.Title, offset: 16, size: 52))
    return;
```

It asks for `cursorpos` and `monitors`, keeps the window inside the monitor the pointer is on, and
moves it with `hl.dsp.window.move()`.

### Global hot keys

```csharp
using PhotinoNetUtils.Platform;

GlobalHotkey.Apply(SettingsService.Instance.Current.GlobalHotkey, ShowMainWindow);
```

`Apply` takes one combination or several separated by `|`, and an empty value turns them off again.
The combinations are registered with the native layer, which owns them on every platform now: a
`RegisterHotKey` on Windows, a passive X11 grab or the desktop's `GlobalShortcuts` portal on Linux,
and an AppKit event monitor on macOS (which needs the Accessibility permission). The Linux and macOS
backends need no window, so `Apply` works at startup; on Windows a registration made before the
window exists is queued and applied when it is created.

A combination another application already holds is refused. On Windows the fallback then polls
`GetAsyncKeyState`, which still fires but also fires while the other application has the focus; on
Linux and macOS the shortcut simply stays inert.

### Termination signals

```csharp
using PhotinoNetUtils.Platform;

using var termination = TerminationSignals.Handle(windowManager.Exit);
windowManager.Run();
```

On Linux the main thread sits inside Photino's native loop, so the runtime's default SIGTERM handling
cannot close the window. `TerminationSignals` routes SIGTERM, SIGINT and SIGHUP to the app's own exit
path; a second signal forces the process down if closing hangs. It is a no-op on Windows, so the same
call is safe everywhere.

### Settings files

```csharp
using PhotinoNetUtils.Services;
using PhotinoNetUtils.Settings;

// The attribute supplies the comment written above the key.
[SettingsModel]
public sealed record MySettings
{
    [Setting(Comment = "The folder MyApp follows.")]
    public string Folder { get; init; } = "";

    [Setting(Comment = "Start with the window hidden.")]
    public bool StartHidden { get; init; }
}

// TOML, with a comment block and one comment per annotated property.
var toml = new TomlSettingsStore<MySettings>(
    Path.Combine(AppPaths.SettingsDirectory("MyApp"), "settings.toml"),
    MySettings.Default,
    MyTomlContext.Default.MySettings,
    legacyReader: text => JsonSerializer.Deserialize(text, MyJsonContext.Default.MySettings),
    legacyPath: Path.Combine(AppPaths.SettingsDirectory("MyApp"), "settings.json"),
    header: "# MyApp settings. Rewritten when settings are saved.");

ISettingsStore<MySettings> store = toml;
var settings = await store.LoadAsync();
await store.SaveAsync(settings);
```

`[Setting("text")]` is shorthand for `[Setting(Comment = "text")]`. The generator and the TypeScript
CLI both accept either spelling, and neither cares how the attribute is laid out.

`SettingsServiceBase<TSelf, T, TPayload>` answers `settings.get`, `settings.save`, `settings.reset`
and `settings.defaults`, raises `Changed` and owns the process-wide `Instance`; the app only supplies
the payload, its defaults, its validation and its side effects:

```csharp
internal sealed class SettingsService
    : SettingsServiceBase<SettingsService, MySettings, SettingsPayload>
{
    public SettingsService() : base(store) { }

    protected override SettingsPayload Payload(MySettings settings) => ...;
    protected override MySettings CreateDefaults() => ...; // only when they depend on the machine
    protected override MySettings Normalize(MySettings settings) => settings with { ... };
    protected override string? Validate(MySettings settings) => ...;
    protected override void OnSaved(MySettings settings) { ... }
}

await SettingsService.Instance.LoadAsync();
```

`Payload` takes the settings value rather than reading `Current`, so the same code describes
`settings.defaults` without swapping the live settings out. `CreateDefaults` copies the store's
defaults; `settings.reset` saves that copy through the normal save path, so `Changed` and
`settings.changed` fire exactly as they do for a save. A save whose payload cannot be read as the
model fails with `error.invalidSettings`, which the app declares in its locale files (see
[Localization](#localization)).

`Instance` is created on first use. The constructor has to be public for the
`new()` constraint, so the base also rejects a second instance: `new SettingsService()` throws and
points at `Instance`.

A missing or unreadable file returns the defaults; writes go through a temporary file and a move, so
a crash midway cannot truncate the file. `legacyPath` is the file from the older layout: when the
target is missing it is read, written in the current format and deleted, which is how a JSON settings
file becomes TOML. When the target already exists the legacy file is deleted without being read, so
two generations of settings are never merged; an unreadable legacy file is kept instead of removed,
because it is the only copy of those values. The model, its validation and the bridge messages
stay in the app; register the model and the payload in the app's serializer context. TOML serialization
writes the configured `header` and each `[Setting]` comment; comments typed into the file are replaced
by the next save. The annotated properties are marked for trimming, so the comments also survive a
trimmed release build.

### SQLite

`SqliteDatabase` wraps the two patterns a desktop app needs: many readers, one writer per file, and
another process that may hold the same file.

```csharp
using PhotinoNetUtils.Data;

var db = new SqliteDatabase(path, new SqliteDatabaseOptions
{
    Pooling = true,
    Wal = true,
    BusyTimeout = 5000
});

var read = await db.ReadAsync(async (connection, token) =>
{
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT name FROM items";
    await using var reader = await command.ExecuteReaderAsync(token);

    var names = new List<string>();
    while (await reader.ReadAsync(token))
        names.Add(reader.GetString(0));
    return names;
});

var write = await db.WriteAsync(async (connection, transaction, token) =>
{
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO items (name) VALUES ($name)";
    command.Parameters.AddWithValue("$name", "example");
    await command.ExecuteNonQueryAsync(token);
});
```

Reads open their own connection and take no gate. Writes take a gate **per database file**, so two
different files can be written at the same time while the same file never has two writers from this
process. SQLite's own busy timeout and a short retry cover another process; no separate lock file is
needed. `WriteAsync` may run its callback again after a busy result, so keep side effects outside the
database out of it.

`ExclusiveAsync` holds the same gate around work that opens its own connections, such as deleting a
database and its `-wal` / `-shm` files. `OpenReadAsync` and `OpenWriteAsync` are for a flow that needs
a long-lived connection; `OpenWriteAsync` does not take the gate by itself.

For a database that travels with a folder, turn WAL and pooling off:

```csharp
var portable = new SqliteDatabase(folderIndexPath, new SqliteDatabaseOptions
{
    Pooling = false,
    Wal = false
});
```

That keeps the whole database in one file, rather than leaving recent writes in a `-wal` that a copy
of the folder would miss.

### Binary tables and media

`DataBlock` is the table format for lists that are too large to justify one JSON object per row. It
is a header, column names, rows and one UTF-8 pool; the page reads numbers in place and decodes only
the strings it draws.

```csharp
using PhotinoNetUtils.Hosting;

var block = new DataBlock(kind: 1)
    .Text("name")
    .Text("path")
    .Number("size")
    .Number("modified")
    .Meta("total", "…");

foreach (var file in files)
    block.Row([file.Name, file.Path], file.Size, file.Modified);

app.MapGet($"/data/{token}/files", () => DataBlockResults.Block(block, from, count));
```

`DataBlockResults.Block` sends the page and puts the whole list's row count in `X-Data-Total`.
`BinaryContent.Bytes` and `BinaryContent.File` send images or other bytes with an ETag,
`Cache-Control` and, for files, range requests:

```csharp
app.MapGet($"/data/{token}/image/{{id}}", (string id) =>
{
    var file = Resolve(id);
    return BinaryContent.File(file, "image/png",
        lastModified: File.GetLastWriteTimeUtc(file),
        maxAge: TimeSpan.FromMinutes(10));
});
```

The shared front-end package mirrors this. A `DataClient` asks the app once for its data base URL,
then reads blocks or raw bytes:

```ts
import {DataClient} from "@t2penbix99wcoxkv3a4g/photino-net-utils";

const data = new DataClient({baseMessage: "app.data"});

const page = await data.readBlock("/files?from=0&count=200");
const png = await data.bytes("/image/42");
const imageUrl = await data.image("/image/42");
```

`decodeDataBlock` and `readDataBlock` are exported for callers that already own the `ArrayBuffer` or
the base URL. `DataClient` uses `decodeDataBlockAsync`, which yields to the event loop while decoding
a large block, so a long recycle bin or batch result does not hold the frame.

### Folder listings

`ListingRoute.Map` serves a folder as pages of a binary block, so the window asks for what it is
about to draw instead of receiving the whole folder. The listing is read once, kept with the
folder's signature, and paged from memory; a sort is a slice of the same list, so scrolling never
walks the disk again:

```csharp
using PhotinoNetUtils.Hosting.Listing;

ListingRoute.Map(app, token, source);   // source : IListingSource
```

A request carries `path`, `from`, `count`, `sort` (`name`, `size`, `modified`, `created`, `type`),
`dir=desc`, and `format=text` for the readable form. `ListingRouteOptions` renames the route and the
wire names, so an app that already has a client contract keeps its own spellings while the block
layout stays the same. The front end reads it with
`DataClient.readBlock("/list?path=…&from=0&count=200")`; `ListingFormat.Dump` turns a block back into
text, which is what makes a listing readable while debugging.

### Front-end logs

`Logging.Initialize` also listens for the page's `log.write` messages, so front-end output lands in
the same Serilog file and console as the host:

```ts
import {Log} from "@t2penbix99wcoxkv3a4g/photino-net-utils";

Log.info("folder opened", {path});
Log.error("thumbnail failed", {path, error});

const files = Log.child("file-list");
files.warn("too many entries", {count});
```

The message, source and optional JSON context are written as one structured event. A plain browser,
where the bridge is unavailable, falls back to `console`. The bridge's own warnings (a malformed
message, a throwing handler, a dropped message) use the same channel. `FrontendLog.Attach()` is
available when an app configures Serilog without calling `Logging.Initialize`.

### Source generators

`PhotinoNETUtils.Generators.dll` adds three incremental generators:

```csharp
[SettingsModel]
public sealed record MySettings
{
    [Setting(Comment = "The folder MyApp follows.")]
    public string Folder { get; init; } = "";
}

[Singleton]
internal sealed partial class MyLinkService
{
    [NativeMessage("system.openUrl")]
    private static NativeResponse Open(NativeContext context) => ...;
}
```

`[SettingsModel]` registers the comments at startup, so `TomlSettingsStore` does not need reflection
for that model. `[Singleton]` writes `Instance`, the `SingletonRegistry` entry, a `Log` field, seals
the class and adds a private parameterless constructor when the class has none. Write the class
without `sealed`; the generated part seals it, and `PNU3006` warns when the modifier is repeated.
Every constructor of a `[Singleton]` class must be private; the generator reports `PNU3005`
otherwise. `Create()` lives inside the class, so it can still call them, and `new` becomes a compile
error for the rest of the app. Because the members are generated into the class, it can inherit any
base class, which the old `Singleton<T>` base could not offer. An abstract class or a record is
rejected (`PNU3002`), because neither can be a singleton. (`Singleton<T>` was removed; use the
attribute.)

`[NativeMessage]` makes the class implement `INativeMessageHandler`; the generator writes the
`HandleAsync` switch over every annotated method, so the class holds no generated method name. A
generated singleton subscribes itself in `Create()`; a plain class subscribes once with
`NativeBridge.Subscribe(this)` and disposes the token. Handlers take one `NativeContext` and return
`NativeResponse?` or `Task<NativeResponse?>`. The class must be `partial`; duplicate message types are
a compile error.

### Singleton registry

`[Singleton]` adds every instance to `SingletonRegistry` while it is constructed, in creation
order; no reflection is involved:

```csharp
foreach (var handler in SingletonRegistry.OfType<INativeMessageHandler>())
    NativeBridge.Subscribe(handler);

var database = SingletonRegistry.Get<Database>();   // throws when it was never created
var player = SingletonRegistry.Find<PlayerService>(); // null instead
```

`All` returns everything and `Count` says how many. A second instance is rejected: a class without
its own constructor gets a private one from the generator, so `new` does not compile, and a class
with its own public constructor is stopped by the registry at run time. The registry belongs to the
library, so one process shares it between the app and every library it loads; types are the keys, so
equal type names in different namespaces do not collide.

A subscription call inside an arbitrary constructor cannot be generated: C# has no partial
constructors, a generator cannot add a base class, and a field initializer cannot reference `this`.
That is the same trade-off as Avalonia's generated `InitializeComponent()` — the generator writes the
body, the constructor calls it once. Reflection could scan for handlers instead, but the release
build is trimmed, so the metadata a scan needs may be gone; the one explicit call is the price of
staying reflection-free.

`[Setting(Min = ..., Max = ...)]` also emits a range check that
`SettingsServiceBase` runs after the app's own `Normalize`, so a hand-edited file cannot leave a
numeric setting outside its range:

```csharp
[Setting(Comment = "Port the local service listens on.", Min = 1, Max = 65535)]
public int ServicePort { get; init; } = 9000;
```

### Analyzers

The same DLL carries three analyzers, and the localization generator:

| Id        | Severity  | Finds                                                                                                                                                                                                     |
|-----------|-----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `PNU2001` | warning   | a payload passed to `Payload<T>()`, `Reply`, `SerializeEvent`, `WebViewEvents.Notify` or `NativeResponse.Success` that is missing `[JsonSerializable]`; a trimmed build would otherwise throw at run time |
| `PNU1201` | warning   | a `[SettingsPayload(typeof(MySettings))]` record without a property for one of the model's `[Setting]` entries, so a new setting never reaches the interface                                              |
| `PNU2101` | warning   | `Localization.Get("…")` with a key that is not in the translation files                                                                                                                                   |
| `PNU2102` | **error** | the same key declared twice in one `.jsonc` file, ignoring case                                                                                                                                           |

`PNU2102` is an error on purpose. Keys are case-insensitive in the backend, the generated
constants and the React translator, so a second spelling of a key would never be read: the loader
keeps the first entry. Fix it by renaming or removing the duplicate in the `.jsonc` file. Do not
delete or weaken the rule to make a build pass — the duplicate would come back as a silently
missing translation.

The analyzers ship in the `Photino.NET.Utils` NuGet package and are picked up automatically by
`PackageReference`. The two localization features read the files added as `AdditionalFiles`:

```xml
<ItemGroup>
    <AdditionalFiles Include="Resources\i18n\*.jsonc" />
</ItemGroup>
```

They then generate `LocalizationKeys` in the project's root namespace, so a call site can be
`Localization.Get(LocalizationKeys.TrayOpen)` instead of a string that may not exist.

### TypeScript settings types

A Roslyn source generator can only add C#, so the TypeScript side is a small CLI. It ships inside
the `Photino.NET.Utils` NuGet package under `tools/net11.0/any/PhotinoNETUtils.CodeGen.dll` with its
`.deps.json` and `.runtimeconfig.json`, and runs on any build machine through `dotnet`:

```bash
dotnet "$PkgPhotino_NET_Utils/tools/net11.0/any/PhotinoNETUtils.CodeGen.dll" \
  --assembly ../MyApp/MyApp/bin/Release/net11.0/MyApp.dll \
  --out ../MyApp/MyApp/UserInterface/src/api/settings.generated.ts \
  --schema ../MyApp/MyApp/UserInterface/src/api/settings.schema.json \
  --i18n ../MyApp/MyApp/Resources/i18n/en.jsonc \
  --i18n-out ../MyApp/MyApp/UserInterface/src/api/i18n.generated.ts
```

`PkgPhotino_NET_Utils` is the package folder MSBuild exposes when the `PackageReference` sets
`GeneratePathProperty="true"`. The command shape is the same on every platform; no per-RID
executable is needed.

It reads the compiled model and writes a `{Model}Generated` interface plus a JSON schema with the
comments and numeric limits; with `--i18n` it also writes the `LocalizationKey` union of every
translated key.

The model is read from metadata, where `#if`, partial files, `const` references and `nameof` are
already resolved, so the interface cannot disagree with the running app. That also means it runs
after the C# compile and a failed compile produces no new files. Two settings sharing one key, or one
assembly declaring two `[SettingsModel]` types, stop the build. An app runs the packaged DLL from
MSBuild targets:

```xml
<ItemGroup>
    <PackageReference Include="Photino.NET.Utils" Version="0.55.2" GeneratePathProperty="true" />
</ItemGroup>

<PropertyGroup>
    <SettingsCodeGenPath>$(PkgPhotino_NET_Utils)/tools/net11.0/any/PhotinoNETUtils.CodeGen.dll</SettingsCodeGenPath>
</PropertyGroup>

<!-- The keys are not a build product; the file is read directly. -->
<Target Name="GenerateLocalizationKeys" BeforeTargets="BeforeBuild"
        Condition="Exists('$(SettingsCodeGenPath)')"
        Inputs="$(MSBuildProjectDirectory)/Resources/i18n/en.jsonc;$(SettingsCodeGenPath)"
        Outputs="$(MSBuildProjectDirectory)/UserInterface/src/api/i18n.generated.ts">
    <Exec Command="dotnet &quot;$(SettingsCodeGenPath)&quot; --i18n &quot;$(MSBuildProjectDirectory)/Resources/i18n/en.jsonc&quot; --i18n-out &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/i18n.generated.ts&quot;"/>
</Target>

<!-- The settings come from the compiled model, so the interface cannot disagree with the app. -->
<Target Name="GenerateSettingsTypes" AfterTargets="CoreCompile"
        Condition="Exists('$(SettingsCodeGenPath)')"
        Inputs="@(IntermediateAssembly);$(SettingsCodeGenPath)"
        Outputs="$(MSBuildProjectDirectory)/UserInterface/src/api/settings.generated.ts;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.schema.json">
    <Exec Command="dotnet &quot;$(SettingsCodeGenPath)&quot; --assembly &quot;@(IntermediateAssembly)&quot; --out &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.generated.ts&quot; --schema &quot;$(MSBuildProjectDirectory)/UserInterface/src/api/settings.schema.json&quot;"/>
</Target>
```

The `Inputs`/`Outputs` keep the targets from running again when nothing changed; a build that only
touches the translation file still refreshes the key union. The front-end `prebuild` script runs
the same DLL for `i18n.generated.ts` when the interface is built outside MSBuild; it resolves the
package from the NuGet cache and needs `dotnet restore` to have run first.

### Localization

```csharp
using PhotinoNetUtils.Localization;

// Resources/i18n/en.jsonc, ja.jsonc, zh-TW.jsonc … embedded in the app's assembly.
Localization.Initialize(typeof(Program).Assembly, "MyApp.Resources.i18n.",
    () => SettingsService.Instance.Language);

var label = Localization.Get("tray.open");       // the current language
var german = Localization.Get("de", "tray.open"); // a specific one
var stored = Localization.Normalize("ja-JP");    // "ja", because that is what the app ships
```

`Normalize` keeps `system`, returns a shipped locale in its canonical spelling, and falls back to the
default for anything the app does not ship. Call `Initialize` first: that is what discovers the
available locales.

A locale is merged over its language and then over the default locale, so a partially translated file
still shows something. `Initialize` also answers `i18n.get` on the bridge, so the React side reads the
same text; register `LocaleRequest` and `LocalePayload` in the app's `JsonSerializerContext`.

Keys are case-insensitive everywhere: `Localization.Get("TRAY.OPEN")`, the generated constants and
`useTranslation()` all resolve the same entry. One file may therefore not declare the same key twice
in different spellings; `PNU2102` fails the build, and the loader keeps the first entry. Fix that by
renaming or removing the key in the `.jsonc` file, not by disabling the check.

A key is a path, not a sentence: lowercase letters, digits and `_`, joined by `.`, as in
`ui.section.open_key`. A text that reads like a translation (`"Account created today"`) is an error (`PNU2103`), because
every call site would become a copy of the sentence and a reword would touch
the code. The C# side turns the path into nested classes and the `_` into a capital:

```csharp
Localization.Get("ui.section.open_key");     // the runtime string
LocalizationKeys.Ui.Section.OpenKey          // the same key, checked by the compiler
```

`ui.section.open_key` becomes `LocalizationKeys.Ui.Section.OpenKey`, so a segment groups its keys
instead of repeating a prefix in every name. The front end is untouched: it keeps the literal key.

A locale may omit a key: the loader merges each locale over its language and then over the default
locale, so the missing text falls back to English, and a key no locale defines is shown as-is.
`PNU2104` warns when one locale lacks a key another declares, and the loader logs one warning per
locale that falls back (plus one per key that no locale defines), so a half-translated language is
visible without opening the UI.

Some keys are the library's rather than the app's: a standard message uses one of these when it cannot
read what it was given, so the app has to declare them in its default locale. Nothing checks them for
you — `PNU2101` only sees the app's own `Localization.Get` calls — and a missing one reaches the user
as the key itself.

Every lookup is case-insensitive, so the library's spelling does not have to match the file's. The
generator only accepts lower-case keys (`[a-z0-9_.]`), which is why the table shows that form.

| key | used by | when |
| --- | --- | --- |
| `error.invalidsettings` | `SettingsServiceBase` | a `settings.save` payload could not be read as the settings model |
| `error.updatecheckfailed` | `UpdateService` | `update.check` could not read the release information |
| `error.unsupported` | `NativeBridge` | a message that expected a reply had no handler |
| `error.invalidjson` | `NativeBridge` | a bridge message was not valid JSON; sent as the error of a reply with no id |

The first two are looked up with `Localization.Get` before the reply leaves, so their text is already
in the user's language. The two bridge ones are sent as the key itself, so the interface shows
`error.unsupported` unless it translates the error text it received.

```jsonc
// Resources/i18n/en.jsonc - one line per key, in every locale the app ships
"error.invalidsettings": "The settings could not be read - open the settings again.",
"error.updatecheckfailed": "Could not check for updates.",
"error.unsupported": "This action is not supported by the running version.",
"error.invalidjson": "The app sent a message the host could not read."
```

### Front-end bridge

```ts
import {
    Native, Log, DataClient, Markdown, useTheme,
    LocalizationProvider, useTranslation, useLocale, loadStrings,
    loadSettings, saveSettings, resetSettings, loadSettingsDefaults,
    getAppInfo, startupStatus, setStartup, openUrl, openLogsFolder,
    checkForUpdates, startUpdateDownload, installUpdate,
} from "@t2penbix99wcoxkv3a4g/photino-net-utils";
```

It ships the `Native` helper and the global `window.external` type declaration, plus the pieces
that match the backend:

| export | what it is |
| --- | --- |
| `Native` | `request`, `send`, `on` (wildcard or per-type), and `available` (false in a plain browser) |
| `Log` | front-end lines into the host's Serilog pipeline, `console` without one |
| `DataClient` | the binary data plane: blocks, bytes and image URLs |
| `LocalizationProvider`, `useTranslation`, `useLocale`, `loadStrings`, `createTranslator` | React localization over `PhotinoNetUtils.Localization` |
| `loadSettings`, `saveSettings`, `resetSettings`, `loadSettingsDefaults` | the four `settings.*` messages, with the defaults cached |
| `getAppInfo`, `startupStatus`, `setStartup`, `openUrl`, `openLogsFolder` | `app.info`, `app.startup`, `system.openUrl` |
| `checkForUpdates`, `startUpdateDownload`, `installUpdate`, `getUpdateStatus`, `onUpdateProgress`, `onUpdateChangelog` | the `update.*` messages and the events they push |
| `useTheme`, `resolveTheme`, `systemPrefersDark` | light/dark/system, following the OS preference |
| `Markdown` | a sanitized Markdown body, for a release note |
| `useWindowControls`, `useWindowDrag`, `useWindowCorners`, `ResizeHandles` | the web-drawn title bar and edges |

The localization provider asks the backend for `i18n.get` on mount, reloads when `settings.changed`
carries a different language setting, and keeps `<html lang>` in sync without rebuilding the
translator when the strings are unchanged. `getAppInfo` and `useWindowCorners` share one cached
`app.info` request. The package has `react >= 18` as a peer dependency; `Markdown` brings `marked`
and `dompurify`, which is why the bundle only pays for it when it is imported.

```tsx
<LocalizationProvider>
    <App/>
</LocalizationProvider>

const t = useTranslation();   // t("tray.open") -> the string, or the key when it is missing
const locale = useLocale();   // "ja", for locale-aware formatting
```

`UserInterface/README.md` documents the same surface for the app author.

### Shared front-end scripts

The npm package ships `scripts/` for the build steps every front-end repeats:

- `generate-code.mjs` — resolves `Photino.NET.Utils` from the NuGet package cache (using
  `NUGET_PACKAGES`, `obj/project.assets.json`, `dotnet nuget locals global-packages` and
  `~/.nuget/packages`) and runs `PhotinoNETUtils.CodeGen.dll` with `dotnet` to generate
  `src/api/i18n.generated.ts`.
- `generate-attributions.mjs` — resolves NuGet packages through the same cache logic (including
  ranged `PackageReference` versions from `obj/project.assets.json`), npm packages, `Cargo.lock`
  crates and `attributions.config.json` extras/overrides, then writes `src/data/attributions.ts`.
- `copy-build.mjs` — replaces `../Resources/wwwroot` with the Vite `build/` output.
- `nuget.mjs` — shared NuGet cache and restored-version resolver used by the scripts.

All three entry scripts run from the app's `UserInterface` directory; `dotnet restore` (or a
successful build) must have populated the package cache first. `UserInterface/README.md` shows the
`package.json` script wiring.

### Front-end window chrome

An app that hides its native title bar draws one instead:

```tsx
const controls = useWindowControls();   // {maximized, minimize, toggleMaximize, close}
const drag = useWindowDrag();           // spread on the strip that moves the window

<header>
    <Brand {...drag}/>
    <DragArea {...drag}/>
    <button onClick={controls.minimize} title="Minimize"/>
    <button onClick={controls.toggleMaximize} title={controls.maximized ? "Restore" : "Maximize"}/>
    <button onClick={controls.close} title="Close"/>
</header>

<ResizeHandles/>                        // a chromeless window has no frame to grab
```

The hooks send `window.minimize` / `window.toggleMaximize` / `window.close` / `window.drag` and track
`window.state`; `ResizeHandles` sends `window.resize` with the edge. The host answers those with
`window.StartDragging`, `window.StartResizing` and `SetChromeless(..., keepFrame: true)`, and must register
`WindowStatePayload` and `WindowResizeRequest` in its `JsonSerializerContext`.

### Corners on Linux

Windows rounds and frames the window itself, because the native layer keeps the frame and only
drops the non-client area. GTK has no such middle ground: an undecorated window is a plain square
with no border, so the interface draws both — which needs a transparent window behind them:

```csharp
// Linux: transparency belongs to the window itself, so it goes on the builder — before the native
// window is realised, which is when GTK still accepts the visual.
var window = new PhotinoWindow()
    .SetChromeless(true)
    .SetTransparent(true);

// After the native window exists: only for one that was not created transparent. It unrealises and
// realises the window again, and returns false when the screen has no RGBA visual at all.
var rounded = LinuxWindow.EnableTransparency(window.WindowHandle);
```

`SetTransparent` picks the screen's RGBA visual and clears the page background while the window is
still being created, which is when GTK accepts a visual. `LinuxWindow.EnableTransparency` does the
same for a window that already exists. Either way, report `rounded` to the interface (in
`app.info`), have it paint `border-radius` and an inset border, and drop the radius while the window
is maximized. `LinuxWindow.CanPaintCorners` answers the same question before the window exists.

`PhotinoWindow.WindowHandle` returns the `GtkWindow*` on Linux, so every helper takes that handle and
nothing is looked up: `LinuxWindow.EnableTransparency`, `UseClientSideFrame`, and the `LinuxGtk`
calls behind them (`Hide`, `Present`, `ShowOnTop`, `SkipTaskbar`, `MakeTransparent`,
`MakeWebViewTransparent`). The overloads that take a title still work but are obsolete — two windows
can share a title, so a lookup can pick the wrong one. `LinuxGtk.Exists` is the exception: it keeps
taking a title, because a handle that has been destroyed is a dangling pointer.

`LinuxGtk` is what the `IsAlive`-style checks and the clipboard watcher use, so the parts that do not
touch a window (`WatchClipboard`, `TryGetPointerPosition`, `CanBeTransparent`, the log routing) are
unchanged.

`PhotinoWindow.WindowHandle` returns the `GtkWindow*` on Linux, so a helper that needs the widget can
take the handle instead of looking the window up by its title.

## Releasing

- Push to `master` runs **Release**; push to `dev/**` runs **Pre Release**.
- A release first bumps the version in `PhotinoNETUtils/PhotinoNETUtils.csproj`, commits the bump
  plus `CHANGELOG.md`, and creates the tag via
  [Release-Workflows](https://github.com/T2PeNBiX99wcoxKv3A4g/Release-Workflows). Extra version
  files are listed in `extra_version_files` and updated with `sync-version` (append `|<key>` to
  limit the replacement, e.g. `UserInterface/package.json|version`).
- The build job produces:
    - the `Photino.NET.Utils` `.nupkg` — containing `lib/net11.0/PhotinoNETUtils.dll`,
      `analyzers/dotnet/cs/PhotinoNETUtils.Generators.dll` and
      `tools/net11.0/any/PhotinoNETUtils.CodeGen.dll` with its `.deps.json` and `.runtimeconfig.json`
    - `photino-net-utils-bridge-<version>.tgz` — the npm package with the bridge and shared scripts
- The packages are attached to the GitHub Release; the release workflow publishes them to GitHub
  Packages. Pre-releases use the npm `next` tag.
- The packaging steps live in the shared
  `csharp_npm_release.yml` workflow in
  [Release-Workflows](https://github.com/T2PeNBiX99wcoxKv3A4g/Release-Workflows). The C# and npm
  builds themselves are separate reusable workflows (`csharp_library_build.yml`, `npm_build.yml`).

## Build

```bash
dotnet build -c Release
dotnet pack PhotinoNETUtils/PhotinoNETUtils.csproj -c Release   # Photino.NET.Utils nupkg
```

The package output is under `PhotinoNETUtils/bin/Release/`; it carries the library, the analyzers
and the framework-dependent CodeGen DLL described under [Consuming](#consuming).

The npm package is built with `npm run pack`:

```bash
cd UserInterface && npm run pack   # photino-net-utils-bridge-<version>.tgz
```

The bridge package is publish-ready:

```bash
cd UserInterface
npm publish
```