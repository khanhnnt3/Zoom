Lazy port from "WheresMyZoomAt" plugin.
All credits to https://github.com/doubleespressobro/WheresMyZoomAt-PoE2

## Features

- Raises the camera zoom-out limit (the game normally clamps it lower).
- **Zoom value** setting (default 30): maximum camera zoom-out distance, editable live in Settings → Plugins → Zoom.
- **Disable mouse wheel zoom** checkbox: when checked, scrolling the mouse wheel no longer zooms the camera.
- The patch re-asserts itself if the game overwrites it, so the zoom limit stays locked after zooming out.

## Install (requires GameHelper 3.0.0+)

**Option A — from GameHelper (recommended):** Settings → Plugins → Add from GitHub → paste `https://github.com/khanhnnt3/Zoom` → install the release.

**Option B — manual:** download `Zoom.zip` from [Releases](https://github.com/khanhnnt3/Zoom/releases) and extract it into `<GameHelper>\Plugins\` so you end up with `Plugins\Zoom\Zoom.dll`.

Settings are stored in `config\settings.txt` next to the plugin DLL.

## Building

The plugin targets `net10.0-windows` (GameHelper2 source tree). Layout expected by the csproj:

```
<X>/GameHelper2/     <- https://github.com/Gordin/GameHelper2 (clone the matching tag)
<X>/Zoom/Zoom/       <- this repo
```

Then `dotnet build -c Release` inside `Zoom/`. To produce the release files (`bin/PluginRelease/Zoom.zip` + `plugin.json`), see `pack-inputs.txt` and run:

```
dotnet <GameHelper2>\GameHelper\bin\Release\net10.0-windows\win-x64\GameHelper.dll --pack-plugin pack-inputs.txt
```

(run from this repo's `Zoom/` directory; update the version in `pack-inputs.txt` and the csproj `<Version>` for each release).