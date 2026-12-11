# OnScreenGifs

Shows GIFs and images from the `assets/` folder in always-on-top windows. By default the mouse passes straight through them to the app behind. Press a hotkey to switch to edit mode, where you can move, resize and adjust them.

## How to run

Open a terminal in the `OnScreenGifs` folder:

```
dotnet run -c Release
```

Always use `-c Release`. A plain `dotnet run` builds a debug version that decodes GIFs about 3× slower.

Put your GIFs and images in [`assets/`](assets/).

## Keybinds

|         Input         |                 Effect                |
|-----------------------|---------------------------------------|
| **Ctrl+Alt+O**        | Toggle edit mode (works from any app) |
| Drag                  |          Move (edit mode)             |
| Mouse wheel           |         Resize (edit mode)            |
| Ctrl + mouse wheel    |        Opacity (edit mode)            |
| Right-click           | Menu (edit mode): opacity, size, sharp pixels, hide, add image, show hidden, open folder, quit |
| Ctrl+C in the console |           Save and quit               |

The console also takes these commands:

|       Command      |                  Effect                |
|--------------------|----------------------------------------|
| `edit`             |            Toggle edit mode            |
| `list`             | List images and whether they are shown |
| `show <name\|all>` |        Bring back hidden images        |
| `hide <name\|all>` |              Hide images               |
| `quit`             |              Save and exit             |

## How playback works

- **Small enough GIFs are fully pre-decoded:** up to 128 MB per GIF and 384 MB in total. They play at about 2–3% CPU.
- **Bigger ones are decoded one frame ahead** on a background thread. They use little memory but some CPU.
- **Clarity:**
  - A GIF shown at less than half its size is shrunk once by exact pixel averaging, which is sharper and uses less memory.
  - Re-sizing triggers a re-decode when needed.
  - The right-click option "Sharp pixels" keeps pixel art crisp when you enlarge it.
- **Smoothness:** frames switch on a precise timer, and the screen only redraws when a frame actually changes.
- **Loading** happens in the background, so a big GIF doesn't freeze the other overlays while it loads.

### Design choices

Each of these came from measuring the running app:

- **A custom GIF decoder replaces Windows' built-in one,** which was too slow. It only redraws the parts of each frame that change, and decodes about 4× faster.
- **WPF's high-quality scaling is only used for still images.** For animations it cost about 30% CPU because it was rebuilt on every frame. Animations use simple linear scaling, which looks the same here because frames are never shown at more than 2× shrink.
- **Pre-decoded frames are copied into one shared bitmap,** instead of one WPF bitmap per frame. That halves memory at the same CPU cost.

## Measured results (Release build)

| Scenario                                                      | Memory | CPU (one core) |
|---------------------------------------------------------------|--------|----------------|
| Nothing shown                                                 | 53 MB  |       0%       |
| Small GIF                                                     | 74 MB  |      ~3%       |
| 1280×720, 120-frame GIF shown at 400 px                       | 175 MB |      ~3%       |
| That GIF, a 1200×1200 one and the small one, at default sizes | 306 MB |      ~15%      |
| Two huge GIFs shown at full size (streamed)                   | 163 MB |      ~55%      |

The last row is a worst case: those test GIFs change every pixel on every frame. Real GIFs usually change only part of each frame, so they cost less.

## Tuning

If you'd rather trade more memory for less CPU, or the other way round, change `PerGifCacheBytes` and `TotalCacheBytes` at the top of [`OverlayManager.cs`](OverlayManager.cs).
