# Singularity

An animated black hole for your Windows desktop. Draw on it or drop files onto it, and watch everything spiral in.

![A black hole with a glowing orange disk](docs/singularity.jpg)

Your real files are never touched: only their pictures on the desktop are swallowed.

## Setup

Requires 64-bit Windows 11 and a graphics card that supports DirectX 11.

Pick one download:

| | Download | Needs |
|---|---|---|
| **Full** (recommended) | `Singularity-full.zip`, about 45 MB | Nothing else |
| **Lite** | `Singularity-lite.zip`, about 1 MB | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64) |

1. **Lite only:** install the .NET 10 **Desktop** Runtime, x64, from the link above, or run this in a terminal:

   ```powershell
   winget install Microsoft.DotNet.DesktopRuntime.10
   ```

2. Unzip the download into a folder of its own, such as `Documents\Singularity`. Avoid `Program Files`: settings are saved next to the app.
3. Run `Singularity.exe`. If Windows shows "Windows protected your PC", that is because the app isn't signed. Choose **More info**, then **Run anyway**.

It covers your desktop icons while it runs. Quit it from its tray icon, next to the clock, to get them back. The icon may be behind the **^** arrow.

## Usage

- **Toolbar on the desktop:** move objects, draw, place more black holes, or clear everything. Drag its left end to move it.
- **Drop files or pictures** onto the desktop to throw them in.
- **Drag** an object to move or throw it. Hold the **right mouse button** and move the mouse around the object to turn it, on its own or during a drag.
- **Ctrl+Z** and **Ctrl+Y** undo and redo while you draw.
- **Tray icon:** left-click to pause, right-click for all settings: colour (or a random one at every start), speed, haze, chaos, object lifespan, displays, start with Windows, and quit. Point at a control to see what it does.

## Updating and removing

- **Update:** quit the app and replace `Singularity.exe`. Your settings stay.
- **Remove:** switch off **Start with Windows** in the tray menu, quit, and delete the folder.

## FAQs

- **"You must install .NET":** you have the lite version without its runtime. Install the **Desktop** Runtime for **x64**, or use the full version.
- **Anything else:** look in `singularity.log`, next to the app.

## Building

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), then run the publish script in the project folder. Both downloads end up in a folder called `dist`.

```powershell
powershell -ExecutionPolicy Bypass -File publish.ps1
```
