# OnScreenGifs

Shows GIFs and images from the `assets/` folder in always-on-top windows. By default the mouse passes straight through them to the app behind. Press a hotkey to switch to edit mode, where you can move, resize and adjust them.

## How to run

### As an exe

Build a single `OnScreenGifs.exe` that includes .NET, so it runs on any 64-bit Windows PC without installing anything:

```
dotnet publish -p:PublishProfile=Exe
```

The exe lands in `publish/`. Copy it anywhere and double-click it. It keeps its `assets/` folder and `overlays.json` next to itself and creates them on the first start. The first start takes a few seconds longer, because the exe unpacks .NET to a temp folder once.

### From the source

Open a terminal in the `OnScreenGifs` folder:

```
dotnet run -c Release
```

Always use `-c Release`. A plain `dotnet run` builds a debug version that decodes GIFs about 3× slower. This uses the project's own [`assets/`](assets/) folder.

Only one copy of the app runs at a time. Closing the manager window saves the layout and quits.

## The manager window

The left side lists everything in `assets/`, including folders inside folders, with a small preview of each image.

- **Eye button:** shows or hides an image. On a folder, it hides everything in it if anything is showing, and otherwise shows everything.
- **Key field:** only for images and folders directly in `assets/`. Click it and press a combination, such as Ctrl+Alt+1. That combination then shows/hides the item from any app, following the same rule as the eye button. Backspace or right-click removes it. A red field means another program already uses that combination.
- **Drag** an image or folder onto a folder to move it. **Drop** files or folders from Explorer to copy them in.
- **Right-click** an item for Rename, Delete (to the Recycle Bin) and Show in Explorer.

The right side shows the settings of the selected image. Changes apply to the overlay immediately. Moving an overlay in edit mode updates them, and clicking an overlay selects it in the list.

- **Opacity** and **width**, with Original / 50% / 200% / 300% buttons.
- **Rotation:** a slider from -180° to 180°, plus 0°, ↺ 90°, ↻ 90° and 180° buttons.
- **Facing:** see [Rotation, flipping and facing](#rotation-flipping-and-facing).
- **Movement:** see [Movement](#movement).
- **Screen position** and **sharp pixels**.

The bar at the bottom shows the latest message; click it to open the full log.

## Fullscreen overlay

The **Fullscreen overlay** button in the manager's toolbar (also in the right-click menu) applies to all images.

- **Off (default):** the overlays are ordinary always-on-top windows. A fullscreen game can cover them.
- **On:** the app puts the overlays back on top whenever another window comes to the front, and checks again every half second. This keeps them above borderless/windowed-fullscreen games and most games set to "Fullscreen" on Windows 10/11.

It never injects anything into a game; it only moves the app's own windows. It cannot draw over a game in true exclusive fullscreen. If the overlays still disappear in a game, switch the game to borderless or windowed fullscreen, or make sure "Disable fullscreen optimizations" is unticked in the game exe's Properties → Compatibility.

## Rotation, flipping and facing

- **Rotation** turns the image around its center. The overlay window grows to fit the turned image. In edit mode only the image itself can be grabbed; the empty corners around it let clicks through.
- **Flip** mirrors the image left to right. On a rotated image the tilt is mirrored too, as in a mirror.
- **Default facing** (Left or Right, Left unless you change it) says which way the image faces in its file. Changing it doesn't move the image.
- **Current facing** is the way it faces on screen: the default facing, or the opposite when it is flipped.

## Movement

Each image can move around the screen on its own, in one of two modes. Only one mode can be on at a time. Moving images turn (flip) to face the way they walk, using their default facing.

- **Move randomly:** the image walks in a straight line to a random point on the chosen monitors, pauses, then picks the next point. The whole image always fits on the screen, above the taskbar.
  - **Random walks go to:** tick *All monitors*, or untick it and choose single monitors (listed left to right, as arranged in Windows display settings). Unticking *All monitors* starts with the monitor the image is on. At least one stays ticked. Monitors are remembered by Windows' display name (`DISPLAY1`…); a chosen monitor that's unplugged is listed as *not connected*, and if none of the chosen ones is connected, the image walks on all of them. Changing the choice makes it pick a new point right away.
- **Follow manual path:** the image walks along points you draw, from the first to the last, then back again, and repeats. It pauses only at both ends.

Settings, per image:

- **Speed:** 10–1000 pixels per second, measured at 100% screen scale.
- **Pause:** either **Random**, a new random length between a minimum and a maximum each time (1–20 s by default), or **Fixed**, the same number of seconds every time.

Movement stops in edit mode (and in area edit mode) and starts again when you leave it. A hidden image doesn't move and keeps its position. After a restart, each image carries on with the walk or pause it was in.

### Drawing a manual path

Click **Set manual movement path** in the manager window, or right-click the image in edit mode and choose Movement → Set manual movement path. The image stops where it is, and that spot is the first point of the path. A dashed line follows the mouse from the last point.

| Input                    | Effect                                                    |
|--------------------------|-----------------------------------------------------------|
| Click                    | Add a point                                               |
| Hold Ctrl                | Keep the line exactly horizontal or vertical              |
| Right-click or Enter     | Finish; the new path replaces the old one and the image starts following it |
| Backspace                | Remove the last point                                     |
| Esc                      | Cancel and keep the old path                              |

While you draw, clicks don't reach the apps behind. The points and lines disappear when you finish. Only the points' coordinates are saved: they mark where the center of the image goes.

### Areas (keep in / avoid)

Click **Areas** on the toolbar to open the area manager. Areas are rectangles on screen that apply to all images:

- **Keep-in areas (green):** random walks stay inside them for the whole walk. Keep-in areas that don't touch work as separate pens: an image only goes where it can get to without leaving green.
- **Avoid areas (red):** random walks go around them, along the shortest way found with A*.

The image's size counts: it never squeezes through a gap narrower than itself. Areas of the same type that overlap or are less than 12 px apart act as one area for walking, but they are still drawn separately. If an image is inside an avoid area, or outside the keep-in areas, it first takes the shortest way out. If there is nowhere it can go, it waits and tries again, and the log says why.

In the area manager:

- **Add keep-in area / Add avoid area:** then press and drag a rectangle on screen. Esc or right-click cancels.
- **On:** only areas that are on apply. An area that's off is kept, and drawn dashed.
- Name, type, position and size can be edited in the list. Positions are in physical screen pixels. **Delete** removes an area.
- **Show areas:** draws the areas on screen, click-through.
- **Area edit mode:** pauses all movement and shows the areas. Drag an area to move it, drag its edges or corners to resize it, right-click it for a menu. Walks are replanned when you leave it. Areas are on top of everything in this mode; hold **Ctrl** to make them click-through and reach what's under them. Turning it on turns the normal edit mode off, and the other way round.

Each image has a **Use areas** checkbox in its Movement section (on by default) to opt out. Manual paths ignore the areas.

## Keybinds

|          Input          |                 Effect                |
|-------------------------|---------------------------------------|
| **Ctrl+Alt+O**          | Toggle edit mode (works from any app) |
| Your own combinations   | Show/hide an image or folder (set in the manager window) |
| Drag                    |          Move (edit mode)             |
| Mouse wheel             |         Resize (edit mode)            |
| Ctrl + mouse wheel      |        Opacity (edit mode)            |
| Shift + mouse wheel     | Rotate in 5° steps (edit mode)        |
| Ctrl + Shift + mouse wheel | Rotate in 1° steps (edit mode)     |
| Right-click             | Menu (edit mode): opacity, size, rotation, flip, default facing, movement, sharp pixels, hide, hide all, show hidden, open manager, quit |
| F2 / Del / Space        | Rename / delete / show-hide the selected item in the manager window |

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

## Saved settings

Everything is saved in `overlays.json` next to the app, per image: position, width, opacity, rotation, flip, default facing (plus the current facing, written for other tools to read), sharp pixels, hotkey, and the movement settings with the path points and the walk in progress. Also saved, for all images: the areas and the *Show areas* setting. Positions of path points and areas are in physical screen pixels.

## Tuning

If you'd rather trade more memory for less CPU, or the other way round, change `PerGifCacheBytes` and `TotalCacheBytes` at the top of [`OverlayManager.cs`](OverlayManager.cs).

Moving images update their position 30 times a second (`MovesPerSecond` in [`Wanderer.cs`](Wanderer.cs)). Each move makes the app wait for the screen redraw of the moved window, which takes longer the more GIFs are showing, so a higher number makes the movement smoother but the app slower to respond.


### TOADD

Screensaver like functionality and an option to make one yourself.
Fix win license for real fullscreen mode