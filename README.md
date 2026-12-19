# MHTML Viewer

A simple mhtml viewer for offline documentation.

<a href="#"><img src="Preview.gif" width="800"></a>

## Project Layout

- `src/App/` contains startup, application paths, install location, JSON source generation, and persisted UI state.
- `src/Shell/` contains the shared WebView shell: navigation, homepage, download jobs, and the app-update flow.
- `src/Windows/` contains the Win32/WebView2 host and native interop layer.
- `src/Android/` contains the Android WebView host, foreground download service, folder picker, and APK update install.
- `src/Services/` contains document indexing, tree generation, MHTML parsing, offline asset lookup, cache storage, 7z streaming, and the docs downloader/updater.
- `src/Models/` contains DTOs and domain records shared by the viewer and services.
- `src/Utilities/` contains small reusable helpers such as embedded resource loading and natural sorting.
- `src/Web/` contains embedded HTML and JavaScript used by the title bar, sidebar, homepage, and document viewer.
- `src/Installer/` contains the WiX MSI project and `build-msi.ps1`.
- `src/Resources/` contains application resources such as `app.ico`.

## Data Folders

- Put captured `.mhtml`, `.mht`, or related local `.html` files under `mhtml/`.
- Optional offline asset mappings are read from `assets/mhtml-uuid.tsv`.
- Collections can also be packed as `data/data.7z` (or split `data.7z.001…` volumes) and are read directly without extraction; folders beside the exe are auto-discovered.
- In-app collection downloads are stored under `download/` with a `data.json`.
- Windows state and WebView2 user data are stored under the system temp directory in `MHTMLViewer/`.
- On Android the workspace defaults to `/storage/emulated/0/MHTMLViewer`, state lives in the app cache.

## Build
- Windows
```powershell
dotnet publish -c Release -f net11.0-windows -r win-x64 -o publish\win-x64
dotnet build src\Installer\MHTMLViewer.wixproj -c Release -o publish\win-x64 -p:ProductVersion=2.26.12190
```
- Android
```powershell
dotnet workload install android
dotnet publish -c Release -f net11.0-android -r android-arm64 -o publish\android-arm64
```

## Documentation Collections
- [Unreal Engine](https://github.com/Velcent/MHTML-Viewer/releases?q=UE-Docs)
- [Unity](https://github.com/Velcent/MHTML-Viewer/releases?q=Unity-Docs)
- [Godot](https://github.com/Velcent/MHTML-Viewer/releases?q=Godot-Docs)
- [Blender](https://github.com/Velcent/MHTML-Viewer/releases?q=Blender-Docs)
  - [ND Blender Addon](https://github.com/Velcent/MHTML-Viewer/releases?q=ND-Docs)

<details>
<summary>Old Collections</summary>
	
- [UnrealEngine 5.8 Documentation](https://archive.org/download/epic-games-offline-documentation/UE-Docs-5.8/)
- [Fortnite Documentation](https://archive.org/download/epic-games-offline-documentation/Fortnite/)
</details>
