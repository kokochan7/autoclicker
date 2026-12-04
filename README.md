# Curad

A small Windows 10/11 app that repeats a key or mouse click when you press a trigger key, or when a chosen icon shows up on screen, with a delay you set in milliseconds. It works with any keyboard, including the SteelSeries Apex 3, and doesn't need SteelSeries GG or any other vendor software running.

It is one small (under 100 KB) `.exe` with nothing to install. It uses .NET Framework 4.8, which is already part of Windows 10 and 11.

## Using it

1. Double-click `Curad.exe`. The first time, Windows may show "Windows protected your PC" because the file isn't signed. Click **More info**, then **Run anyway**.
2. Pick the macro on the left (or click **+ New**).
3. Click **Trigger key** and press the key or mouse button that starts the macro. Any key works, plus right, middle, and the two side mouse buttons.
4. Click **Key to repeat** and press the key or mouse button to play.
5. Choose a **Playback option** and set **Delay between presses (ms)**.

Changes save automatically. Closing the window keeps the app running in the system tray; right-click the tray icon to turn macros off or exit. The **MACROS ON / OFF** button turns every macro off at once, and the trigger keys go back to normal.

## Playback options

| Option | What a trigger press does |
| --- | --- |
| Play once | Plays the key once. |
| Play multiple times | Plays the key the set number of times, delay apart. |
| Toggle continuous playback on/off | Starts repeating. The next press stops it. |
| Play while assigned key is pressed | Repeats while you hold the trigger, stops when you let go. |
| Queue | Adds the set number of presses to a queue that plays in order. |

**Hold each press (ms)** is how long each key stays down. Some games miss presses shorter than about 15 to 30 ms. It is always kept shorter than the delay.

**Block the trigger key's normal action** stops the trigger key from also doing its usual job while macros are on.

## Limiting a macro to one app

By default a macro works everywhere on the PC. To make it work only in your game, use **Only in app**: open the list and pick the game from the running apps, or click **Pick by clicking its window** and then click the game window.

While another app is in front:
- the trigger key does its normal job and nothing plays,
- an image trigger stops checking the screen,
- anything already playing (like a toggle) pauses, and picks up again when you switch back.

Choose **Any app (whole PC)** to go back to working everywhere. Apps are matched by their file name (like `game.exe`), so it keeps working after the game restarts.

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
| Live | Shows the best match it currently sees, how long the icon has been up and when the last press was. **Open log** shows a history. |

The screen is only watched while macros are on. Curad's own window is ignored while it's the active window, so its preview never counts. Once the icon has been found, Curad checks that spot first on every check and searches the whole area every 0.6 seconds or so, which keeps CPU use very low. If the game uses exclusive fullscreen and nothing is ever found, switch it to borderless or windowed mode. Pictures are kept in `%APPDATA%\Curad\images`.

Everything the watcher does is written to `%APPDATA%\Curad\image-log.txt` (kept under 1 MB): each appearance and press, errors, and once a minute the lowest, average and highest match it saw. If a press is ever missed, the log shows whether the icon wasn't recognised (match below the setting), was recognised but the game ignored the press, or the screen couldn't be read.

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
