# Curad

A small Windows 10/11 app that repeats a key or mouse click when you press a master key, or when a chosen icon shows up on screen, with a delay you set in milliseconds. It works with any keyboard, including the SteelSeries Apex 3, and doesn't need SteelSeries GG or any other vendor software running.

It is one small (under 100 KB) `.exe` with nothing to install. It uses .NET Framework 4.8, which is already part of Windows 10 and 11.

## Using it

1. Double-click `Curad.exe`. The first time, Windows may show "Windows protected your PC" because the file isn't signed. Click **More info**, then **Run anyway**.
2. Pick a profile at the top left. Under **Master key**, click the button and press the key or mouse button that will start and stop the profile. Any key works, plus right, middle, and the two side mouse buttons.
3. Pick a macro in the list (or click **+ New**).
4. Click **Key to repeat** and press the key or mouse button to play.
5. Choose a **Playback option** and set **Delay between presses (ms)**.
6. Press the master key to start every macro in the profile. Press it again to stop them all.

Changes save automatically. Closing the window keeps the app running in the system tray (or exits it, if you choose that in **Settings**); right-click the tray icon to turn macros off or exit. The **MACROS ON / OFF** button turns every macro off at once, and the master keys go back to normal.

## Playback options

| Option | What happens when the master key switches the profile on |
| --- | --- |
| Play once | Plays the key once. |
| Play multiple times | Plays the key the set number of times, delay apart. |
| Toggle continuous playback on/off | Repeats until the next press switches the profile off. |
| Play while the master key is held | Repeats while you keep the master key held down, stops when you let go. |
| Queue | Adds the set number of presses to a queue that plays in order. |

**Hold each press (ms)** is how long each key stays down. Some games miss presses shorter than about 15 to 30 ms. It is always kept shorter than the delay.

The master key never reaches the game while it is in use, so pick a key the game doesn't need.

## Settings

The **Settings** button (top right, also in the tray menu) holds app-wide options. Changes apply straight away.

| Setting | What it does |
| --- | --- |
| When I close the window | **Keep Curad running in the tray** (macros keep working) or **Exit Curad completely**. |
| Start Curad when Windows starts | Starts it hidden in the tray when you sign in. |
| Start hidden in the tray when I open it myself too | Opens to the tray instead of the window. |
| Beep when a master key switches a profile | Turns every profile's beep off at once. |
| Show the on-screen ON/OFF bars | Hides every profile's bar at once. |
| New image macros | The match % and check interval a macro gets when you switch it to an image trigger. |

**Open settings folder** opens `%APPDATA%\Curad` (settings and pictures, handy for a backup). **Reset these settings** puts these options back to their defaults and turns off starting with Windows; your profiles and macros are kept.

## Profiles

Macros are grouped into **profiles**, for example one per game. Pick a profile at the top left; the list below it shows that profile's macros, and its settings are at the top of the editor. **+ Profile** adds one, **Delete profile** removes it with its macros, and **In profile** in the macro editor moves a macro to another profile.

Everything set on a profile applies to all of its macros:

- **Only in app**: the macros only work while that app is in front. Open the list and pick the game from the running apps, or click **Pick by clicking its window** and then click the game window. **Any app (whole PC)** means they work everywhere.
- **Master key**: the one key for the profile. Macros don't have their own trigger keys any more. One press switches the profile on, which starts every key macro in it and starts watching for its images. The next press switches the profile off and stops everything. It only works while the profile's app is in front (or anywhere, for an "any app" profile), and the key itself doesn't reach the game. A short beep tells you which way it went (high = on, low = off); untick **Beep** to turn that off. **None** removes the key. To start some macros separately from others, put them in a different profile with its own master key.
- **Status bar**: a small bar on screen that shows the profile's name and **ON** (green) or **OFF** (red), and flips the moment you press the master key. Drag it anywhere; its spot is remembered. It stays on top of the game, never takes the keyboard focus, and is left out of screen captures, so it can't hide an icon from image detection (it also won't show in screenshots or recordings). Tick **Lock the bar in place** to make clicks go straight through it. It shows while the profile's app is in front, or while Curad's window is open so you can place it. It appears for profiles with a master key and is on by default; untick **Show an ON/OFF bar** to hide it. Like any overlay, it can't show over a game in exclusive fullscreen, so use borderless or windowed mode.
- **Profile is on**: the same switch, by hand. The state is remembered after a restart.

While the profile's app isn't in front:
- the master key does its normal job and nothing plays,
- image triggers stop checking the screen,
- anything already playing (like a toggle) pauses, and picks up again when you switch back.

Apps are matched by their file name (like `game.exe`), so it keeps working after the game restarts. Macros from earlier versions are put into profiles automatically: one "Default" profile for macros that worked in any app, and one profile per app for macros limited to an app, so they keep working the same way. Macros that had their own trigger key are grouped by that key: the key becomes the profile's master key, and macros with a different key move to their own profile named after the key (for example "Diablo IV (Mouse 4 (back))").

## Pressing a key when an icon appears

A macro can start from a picture on screen instead of a key:

1. Set **Start when** to **An image appears on screen**.
2. Under **Image to watch for**, click **Capture from screen**, then drag a tight box around the icon while it's showing in the game. (Or use **Load image file...** for a screenshot you already have. Capturing is better because it matches the size the game draws it.)
3. Click **Key to press** and press the key or mouse button to send.
4. Leave **Playback option** on **Play once**.

Now each time the icon appears, the key is pressed once. It won't press again while the icon stays up; it has to go away and come back first. The other playback options work too: **Play while assigned key is pressed** repeats the key for as long as the icon is showing.

| Setting | What it does |
| --- | --- |
| Match needed (%) | How close the screen has to look to the picture. 90 is a good start. Lower it if the icon is missed (glow, animation), raise it if it fires on the wrong thing. |
| Check screen every (ms) | How often to look. 200 ms is quick enough for most things; smaller is faster but uses more CPU. |
| Where to look | **Pick area** limits the search to part of the screen, which is faster and avoids false matches. **Whole screen** searches every monitor. |
| Press again if still there (ms) | If the icon is still showing this long after a press, press again. Use it when the game sometimes misses a press (for example 1500). 0 means only once per appearance. |
| Matching | **Ignore brightness changes** still matches when the game flashes or the scene gets darker. **Also find it 10–20% bigger or smaller** helps if the game's UI scale changes (uses more CPU while the icon hasn't been found yet). **Fast DirectX capture** reads the screen with Windows' desktop duplication: cheaper on big screens and works with more fullscreen games. It's experimental and falls back to normal capture by itself if it can't be used. |
| Live | Shows the best match it currently sees, how long the icon has been up and when the last press was. It's only worked out while the editor shows that macro. |

The screen is only watched while macros and the macro's profile are on. Switching a profile back on presses again for an icon that is already showing. Curad's own window is ignored while it's the active window, so its preview never counts. Once the icon has been found, Curad checks that spot first on every check and searches the whole area every 0.6 seconds or so, which keeps CPU use very low. If the game uses exclusive fullscreen and nothing is ever found, switch it to borderless or windowed mode. Pictures are kept in `%APPDATA%\Curad\images`.

## Good to know

- If the game runs as administrator, Windows won't let a normal app send it keys. Curad notices this and shows a warning. Right-click `Curad.exe` and choose **Run as administrator**.
- Some online games don't allow macro tools. Check the game's rules before using it there.
- Settings live in `%APPDATA%\Curad\settings.ini`. Macros saved by earlier versions are brought over automatically.
- Start it hidden in the tray with `Curad.exe --tray`.

## Building

With the .NET 8 SDK on Windows or Linux:

```
dotnet test tests/AutoClicker.Tests.csproj
dotnet build AutoClicker.csproj -c Release
```

The app is written to `bin/Release/net48/Curad.exe`.
