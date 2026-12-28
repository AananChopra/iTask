# iTask

macos-style menu bar + dock for windows 11. top bar up top, floating dock at the bottom, the whole vibe.

it sits on top of explorer instead of replacing it, so start, alt+tab, win+r, notifications, file explorer and all that keep working like normal. it hides the windows taskbar while it's running and puts it back when you quit.

> the code lives on the `dev` branch. `main` is just this readme.

![itask on a windows 11 desktop: top bar up top, dock at the bottom](docs/screenshots/desktop.jpg)

## what you get

### top bar

![the top bar](docs/screenshots/top-bar.png)

- the apps you have open, on the left. click one to jump to it, click again to minimize, right click to see its windows
- maximized windows stop right under the bar, they never slide under it
- date and time like `12th December 18:34`

each thing on the right opens its own little frosted glass dropdown, like on a mac.

| | |
|---|---|
| ![wifi dropdown](docs/screenshots/wifi.png) | **wifi**: turn it on/off, see what's nearby, and join open or personal Wi-Fi networks from the menu. Enter the password there for a new network. Use Wi-Fi Settings for hidden networks or initial enterprise setup. |
| | **bluetooth**: turn it on/off, see paired devices and their connection status, and find or pair nearby devices. Windows handles any pairing confirmations. |
| ![sound dropdown](docs/screenshots/sound.png) | **sound**: volume slider, mute, and switch where the sound goes (speakers, headphones, your monitor, whatever) |
| ![brightness dropdown](docs/screenshots/brightness.png) | **brightness**: works on your laptop screen and on external monitors too (anything that supports ddc/ci, which is most of them) |
| ![battery dropdown](docs/screenshots/battery.png) | **battery**: how much you've got, if it's charging, time left, battery saver |
| ![calendar dropdown](docs/screenshots/calendar.png) | **calendar**: click the date and time |
| ![hidden tray icons](docs/screenshots/tray.png) | **hidden icons**: the little arrow opens your tray icons. they still work, clicks go straight to the real apps |
| ![the itask menu](docs/screenshots/menu.png) | **the `···` menu**: itask settings, windows settings, task manager, and a way to flag a problem the second you see it |

### dock

![the dock magnifying under the cursor](docs/screenshots/dock-magnify.png)

- your running apps, grouped per app, with nice sharp icons
- right-click any launchable app in the dock and choose **Keep in Dock** to keep it available after it closes. Choose **Remove from Dock** to unpin it.
- hover magnification, a little bounce when you click, and a short bar under each running app. The focused app gets a wider bar.
- three modes, pick one in settings:
  - **always**: it's just always there, and maximized apps stop above it
  - **hide over full-size apps** (the default): hangs out on the desktop and over normal windows, slides away when an app goes fullscreen or maximized
  - **auto-hide**: stays out of the way until you want it
- when it's hidden, shove your cursor against the bottom edge of the screen and it pops back up
- got a ton of apps open or a small screen? the icons shrink so everything fits
- playing a game or watching something fullscreen? both bars get out of the way, even if the game is in a framed window that's as big as the screen. alt+tab out and they come right back

### pick a window

![choosing between two file explorer windows](docs/screenshots/window-picker.png)

got more than one window of the same app (say two edge windows)? click its icon and pick which one. right click always shows the list, with close. loads of windows? it scrolls

### multiple displays

every display gets its own top bar and dock. each dock hides based on what's on *its* screen, so a maximized app on one monitor doesn't mess with the other one. plugging monitors in and out, changing scaling, mixing a 1080p monitor with a high-res laptop screen, portrait monitors, monitors in weird spots, all fine.

## itask settings

`···` at the top left, then **itask settings**. it's a normal window, shows up in the dock, comes to the front when you click it, all that. stuff applies instantly, no save button:

- start itask when windows starts (it skips the long wait windows gives normal startup apps)
- check for updates (on by default). once a day itask asks github if there's a newer version, and if there is, the `···` menu gets a little dot and an **update available** item that opens the release page
- install updates automatically (off by default). available in signed builds installed in the default location. itask downloads and verifies the installer, then installs it and restarts itask after five minutes without input, outside full-screen apps. start-at-sign-in and your other settings are preserved
- dock mode, icon size, magnification (or turn magnification off)
- show or hide each thing in the top bar (open apps, hidden icons, wifi, bluetooth, sound, brightness, battery, date, time)

<img src="docs/screenshots/settings.png" alt="itask settings" width="420">

everything gets saved to `%APPDATA%\iTask\settings.json` if you ever wanna poke at it by hand (restart itask after editing it yourself).

## installing it

grab the installer and run it. that's it, no .net or anything else needed.

- `iTask-Setup-x.y.z-x64.exe` for pretty much every windows pc
- `iTask-Setup-x.y.z-arm64.exe` for arm laptops (snapdragon and friends)

it installs just for you (no admin prompt), puts itask in your start menu, and asks if you want it to start with windows. it shows up in settings > apps like anything else, so uninstalling is the normal way. uninstalling puts the windows taskbar back first, and your settings stick around in case you come back.

heads up: windows might show a blue "windows protected your pc" box the first time. that's because the installer isn't signed with a paid certificate yet. hit **more info**, then **run anyway**.

installing a newer version over an old one just works. if itask is running, setup closes it properly first.

## building it yourself

you need windows 11 and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```
git clone https://github.com/AananChopra/iTask.git
cd iTask
git checkout dev
dotnet build src/iTask.csproj -c Release
src\bin\Release\net8.0-windows10.0.19041.0\iTask.exe
```

wanna build the installers too? install [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`), then:

```
.\installer\build.ps1
```

that publishes itask for x64 and arm64 and drops both installers in `artifacts\`. add `-Arch x64` if you only want one.

### signed releases

Install the Windows SDK signing tools and make your trusted Authenticode code-signing certificate and private key available in `Cert:\CurrentUser\My`. Build and verify both installers with:

```powershell
.\installer\build.ps1 -RequireSigning -SigningCertificateThumbprint '<certificate store thumbprint>'
```

The build timestamps the installer and uninstaller signatures and embeds the signing certificate's SHA-256 fingerprint in iTask. Upload both installers as assets on the stable GitHub release tagged `v` followed by the exact project version. Bump the version for each release. Users need to install the first signed build manually, then turn on **Install updates automatically**. A replacement signing certificate also needs a manual bootstrap because existing builds trust the embedded certificate fingerprint.

### commands

| command | what it does |
| --- | --- |
| `iTask.exe` | starts it (only one copy runs at a time) |
| `iTask.exe --quit` | tells the running one to close properly |
| `iTask.exe --restore-taskbar` | panic button. stops itask and forces the windows taskbar back |

## if something's acting weird

- **windows taskbar didn't come back?** run `iTask.exe --restore-taskbar`. itask saves your taskbar setting before it touches anything, so even after a crash it puts things back the next time it starts
- **windows stuck "always on top" after win+d.** windows 11 sometimes brings windows back from show desktop as always-on-top, which buries everything else under them. itask quietly undoes that. anything you pinned on purpose with powertoys is left alone
- **no brightness icon on one of your monitors.** that monitor doesn't do ddc/ci (some tvs, usb/displaylink docks, a few cheap panels), or it's switched off in the monitor's own menu
- **some app won't come back from the dock.** apps running as admin can ignore normal apps like itask, that's a windows security thing. the on-screen keyboard has a workaround so that one works
- **itask crashed?** it comes back by itself in a few seconds. if it crashes over and over it stops trying and gives you the windows taskbar back instead
- **bars froze or menus won't open.** windows has a hard limit on how many drawing objects an app can hold, and once that's hit the app can't draw anymore. itask keeps an eye on its own count and restarts itself in a few seconds (the windows taskbar flashes for a moment) before it gets there. if it ever happens, look for `Health:` lines in the log, they say what was going on
- **something keeps going wrong?** `···` at the top left, then **note a problem now** the moment you see it, and **open issue log** later. it's a short diary of starts, wakes, restarts and problems, with how itask was doing at the time (`%LOCALAPPDATA%\iTask\issues.log`), perfect for pasting into a bug report
- **logs** with all the detail live at `%LOCALAPPDATA%\iTask\iTask.log`

## how it plays with explorer

the nerdy bits, if you care:

1. saves your taskbar's auto-hide setting, turns auto-hide on and hides the taskbar window. all of it gets undone when you quit (or on the next launch after a crash)
2. registers the top bar as a shell appbar so maximized windows fit under it
3. hosts the tray area next to explorer using [ManagedShell](https://github.com/cairoshell/ManagedShell), so tray icons can live in the top bar. they get handed back to explorer when you quit
4. tracks your windows the same way the real taskbar does
5. the bars never steal focus and don't show up in alt+tab. the frosted glass is drawn by windows' own compositor, so it doesn't flicker when you switch apps

## what's where

```
src/
  AppHost.cs          starts everything up, one top bar + dock per display
  Dock/               the dock, its magnification and the auto-hide logic
  TopBar/             the top bar, plus Flyouts/ for all the dropdowns and the calendar
  SystemInfo/         wifi, bluetooth, sound, brightness (wmi + ddc/ci), battery, clock
  WindowsIntegration/ window tracking, focus stuff, display info, win32 glue
  ShellIntegration/   hiding the taskbar, appbars, tray hosting
  UI/                 glass windows, theming, styles, the settings window
  Configuration/      settings file + start with windows
installer/
  iTask.iss           the inno setup script
  build.ps1           publish + build the installers in one go
```

## release notes

### 0.1.14

installs right over the top and keeps your settings.

- **join wifi from the top bar.** pick a new network, type the password in the dropdown, and connect there. there's a show button if you want to check what you typed.
- **bluetooth in the top bar.** switch it on or off, see what's connected, and find and pair nearby devices. hide the icon in itask settings if you don't use it.
- **keep apps in the dock.** right-click an app and choose **keep in dock**. it'll stay there after you close it. running apps get a little bar underneath, and the app you're using gets a wider one.
- **hidden icons come back without a restart.** turn the hidden icons menu back on in settings and the arrow comes back right away.

itask still tells you when there's an update. this one's unsigned, so grab the installer from github as usual.

### 0.1.13

- **brightness icon going missing.** since 0.1.9 itask starts the second you sign in, and on some laptops windows isn't ready to report the screen's brightness that early, so the brightness icon just didn't show up. now itask keeps asking for a couple of minutes and the icon appears as soon as windows answers

### 0.1.12

- **update notifications.** from this version on, itask tells you when a newer one is out: a dot on the `···` menu and an **update available** item that takes you to the download. it checks github once a day and never installs anything by itself. you can turn it off in itask settings

if you're on 0.1.11 or older you won't get the notice, so grab this one by hand. every update after it, itask will point you to.

### 0.1.11

installs right over the top and keeps your settings.

- **the bars going black or empty after sleep.** sometimes after waking the dock or top bar came back black, or empty with clicks going straight through it, until you opened another app. now itask redraws everything after every wake, and checks its own bars every few seconds so it can fix a broken one by itself (the issue log says when it does). itask also draws everything without the graphics chip now, which is what fixed the dock's old blank-after-sleep problem
- **faster start when you turn your laptop on.** windows holds normal startup apps back for a while after you sign in. itask now starts from its own sign-in task instead, which skips most of that wait (on my laptop the bars show up about 30 seconds after signing in instead of about 50). no admin needed, and the switch in itask settings still turns it on and off
- **less memory.** itask starts at about 60 mb instead of 160. on one machine it grew to over 1.5 gb while a game was running; if it ever gets past 1.5 gb it restarts itself, never while a fullscreen game is in front
- the issue log notes when memory climbs, so leaks are easy to spot

heads up: if the dock feels less smooth on battery, check your screen's refresh rate. lots of laptops drop from 120/165 hz to 60 hz on battery, and that's what you're feeling, not itask

older versions: see [releases](https://github.com/AananChopra/iTask/releases).

## what's next

- signing the installer so windows stops side-eyeing it
- whatever breaks next lol

## credits

- [ManagedShell](https://github.com/cairoshell/ManagedShell) (apache 2.0) does the heavy lifting for tray icons and window tracking
- dock magnification is ported from a react macos dock component

## found a bug?

reach out at aanan@seinexa.ai. the issue log (`···` at the top left, then **open issue log**) helps a ton if you can paste it in, just skim it first since it has the titles of your open windows
