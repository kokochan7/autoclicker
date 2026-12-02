# Click++

A small Windows 10/11 app that repeats a key or mouse click when you press a trigger key, with a delay you set in milliseconds. It works with any keyboard, including the SteelSeries Apex 3, and doesn't need SteelSeries GG or any other vendor software running.

It is one 66 KB `.exe` with nothing to install. It uses .NET Framework 4.8, which is already part of Windows 10 and 11.

## Using it

1. Double-click `Click++.exe`. The first time, Windows may show "Windows protected your PC" because the file isn't signed. Click **More info**, then **Run anyway**.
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

## Good to know

- If the game runs as administrator, Windows won't let a normal app send it keys. Right-click `Click++.exe` and choose **Run as administrator**.
- Some online games don't allow macro tools. Check the game's rules before using it there.
- Settings live in `%APPDATA%\Click++\settings.ini`. Macros saved by the earlier AutoClicker version are brought over automatically.
- Start it hidden in the tray with `Click++.exe --tray`.

## Building

With the .NET 8 SDK on Windows or Linux:

```
dotnet test tests/AutoClicker.Tests.csproj
dotnet build AutoClicker.csproj -c Release
```

The app is written to `bin/Release/net48/Click++.exe`.
