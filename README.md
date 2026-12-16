# MHTML Viewer

A simple mhtml viewer for offline documentation.

<a href="#"><img src="Preview.gif" width="800"></a>

## Project Layout

- `src/App/` contains startup, application paths, JSON source generation, and persisted UI state.
- `src/Windows/` contains the Win32/WebView2 host and native interop layer.
- `src/Services/` contains document indexing, tree generation, MHTML parsing, offline asset lookup, and cache storage.
- `src/Models/` contains DTOs and domain records shared by the viewer and services.
- `src/Utilities/` contains small reusable helpers such as embedded resource loading and natural sorting.
- `src/Web/` contains embedded HTML and JavaScript used by the title bar, sidebar, and document viewer.
- `src/Resources/` contains application resources such as `app.ico`.

## Data Folders

- Put captured `.mhtml`, `.mht`, or related local `.html` files under `mhtml/`.
- Optional offline asset mappings are read from `assets/mhtml-uuid.tsv`.
- Runtime state and WebView2 user data are stored under the system temp directory in `MHTMLViewer/`.

## Build
- Windows
```powershell
dotnet publish -c Release -f net11.0-windows -r win-x64 -o publish\win-x64
dotnet build src\Installer\MHTMLViewer.wixproj -c Release -o publish\win-x64 -p:ProductVersion=2.26.12151
```
- Android
```powershell
dotnet publish -c Release -f net11.0-android -r android-arm64 -o publish\android-arm64
```

## Collections
- [UnrealEngine 5.9 Documentation](https://github.com/Velcent/MHTML-Viewer/releases/tag/UE-Docs-5.9)
- [Unity 6.7 Documentation](https://github.com/Velcent/MHTML-Viewer/releases/tag/Unity-Docs-6.7)
- [Blender 5.3 Documentation](https://github.com/Velcent/MHTML-Viewer/releases/tag/Blender-Docs-5.3)

<details>
<summary>Old Collections</summary>
	
- [UnrealEngine 5.8 Documentation](https://archive.org/download/epic-games-offline-documentation/UE-Docs-5.8/)
- [Fortnite Documentation](https://archive.org/download/epic-games-offline-documentation/Fortnite/)
</details>
