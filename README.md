Lazy port from "WheresMyZoomAt" plugin.
All credits to https://github.com/doubleespressobro/WheresMyZoomAt-PoE2

## Features

- Raises the camera zoom-out limit (the game normally clamps it lower).
- **Zoom value** setting (default 30): maximum camera zoom-out distance, editable live in Settings → Plugins → Zoom.
- **Disable mouse wheel zoom** checkbox: when checked, scrolling the mouse wheel no longer zooms the camera.
- The patch re-asserts itself if the game overwrites it, so the zoom limit stays locked after zooming out.

Settings are stored in `config/settings.txt` next to the plugin DLL.