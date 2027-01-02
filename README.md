# Movie Log Desktop

Windows version of [Movie Log](https://github.com/AhmetBgr/movie-log). Same pages and code, running in a WPF window
(Blazor Hybrid) instead of a browser, plus **Library > Ready**: the movies and shows you have as files.

- Run: `publish\MovieLog.exe` (needs the .NET 10 Desktop Runtime and WebView2)
- Build and restart: `Update.bat` (or `dotnet publish -c Release -o publish`)
- Your data: `%LocalAppData%\MovieLog\data`, one file per key. Errors go to `error.log` next to it.

## Moving from the web version

Web app: Data Hub > *Export whole save file*. Desktop app: Data Hub > import that file.

## Ready

- `Ready/MediaNameParser.cs` reads title, year and episode from file and folder names.
- `Ready/ReadyService.cs` scans and watches the folders and matches titles on TMDB.
- `Ready/PlaybackTracker.cs` asks PotPlayer for the current file and position every 2 seconds while the app is open.
- `Ready/ScreenshotGrabber.cs` takes the random screenshots. Needs ffmpeg: `winget install Gyan.FFmpeg`.
- Folders, matches and progress stay on this PC: they are not in backups or Gist/Supabase sync.

## Tabs

Links to other sites, and pages of the app opened with Ctrl+click or the middle button, open as tabs in the window.
Shift+click opens a page of the app in its own window. Links to the web version open the same page in the app. The tab bar shows while there is more than one tab.

- Ctrl+Tab and Ctrl+Shift+Tab switch tabs; Ctrl+W or the middle button closes one. The first tab stays.
- Sign-ins on other sites are kept in `webview` next to the data folder. Some (Google) refuse to sign in inside an app:
  the button at the right of the address opens the page in your browser.
- The address can be changed; words without a dot are searched on Google. If Reddit blocks a search, open `reddit.com` there first.
- The tab bar is in `Desktop/AppWindow.cs`, the pages in `Desktop/AppTab.cs`.

## What it remembers

- `window.json` next to the data folder: window size, position, zoom and the last main page (`Desktop/WindowMemory.cs`).
- View, sorting and open panels per tab: `localStorage` of the page; for Ready, the `ready_*` data files.

## Color themes

The palette button in the top bar switches themes. They are defined in `wwwroot/css/themes.css`: every color in the app is
written as `var(--t-role, original color)`, so a theme is one block of role values. New themes also need a line in
`Components/ThemePicker.razor`. Use the roles for new colors too, or they won't follow the theme.
