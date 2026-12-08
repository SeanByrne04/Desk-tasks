# Desk-tasks

A desktop widget fixed to the users desktop, pulling a list from Google tasks using Google apps script.

Only the text is drawn (with a soft shadow), so it blends into your wallpaper. It sits behind all other windows like a desktop widget, follows the Windows accent colour, and syncs through a small Google Apps Script web app that only touches one dedicated task list.

## Features

- Click a task to tick it off. Ticked tasks fade out after a few seconds, so a misclick can be undone.
- Double-click a task to edit it (Enter saves, Esc cancels).
- Hover over a task and click × to delete it.
- Click **+ Add task** to type new tasks (Enter saves and keeps the box open, Esc closes it).
- Right-click for options: refresh, show/clear completed tasks, open Google Tasks, edit settings, run at startup.
- Changes made on another PC or in Google Tasks show up on the next poll.

## Build

No install needed. Run `build.bat`. It uses the C# compiler that ships with .NET Framework 4.x on Windows and produces `DeskTasks.exe`.

## Setup

1. Deploy the companion Apps Script as a web app (it must handle the `list`, `add`, `complete`, `uncomplete`, `rename`, `delete` and `clear` actions and check the key).
2. Run `DeskTasks.exe` once. It creates `DeskTasks.ini` next to itself.
3. Right-click the widget > **Edit settings...**, then paste in the web app `url` (ends in `/exec`) and `key`.
4. Right-click > **Reload settings**.

`DeskTasks.ini` also controls colour, font size, shadow, screen corner, margins, width, max height, monitor, poll interval and whether completed tasks stay visible. It contains your key, so it's ignored by git.
