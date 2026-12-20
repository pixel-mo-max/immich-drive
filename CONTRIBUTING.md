# Contributing

Bug reports and pull requests are welcome, in English or French.

## Code map

- `src/ImmichClient.cs`: Immich API
- `src/SyncEngine.cs`: two-way sync
- `src/SyncRoot.cs`, `src/Cloud.cs`: Windows Cloud Files API
- `src/Thumbnails.cs`: thumbnails for Explorer (COM)
- `src/App.cs`, `src/MainWindow.*`, `src/About.cs`: tray icon and windows
- `tests/`: simulated Immich server and end-to-end tests

## Constraints

- The code must compile with the C# 5 compiler included with Windows: no string interpolation, no `?.`, no `out var`.
- No external dependency.
- Every text shown to the user exists in both languages: `L.T("français", "English")` in the code, `[[français|English]]` in the XAML.
- Nothing the app does may delete a photo from the Immich library. Deleting locally only removes it from the album.

## Before opening a pull request

Build with `-Tests` and run `dist\tests\Tests.exe` (about 4 minutes). It must end with `TOUT EST BON` ("all good"). The tests use their own settings and folder, so they do not disturb an installed copy.

Contributions are accepted under the project's license, AGPL-3.0.
