# AI QUOTA MONITOR

A compact Windows desktop app for monitoring remaining **Gemini** and shared **Claude + GPT** quotas across your Google Antigravity accounts in one place.

## Features

- Monitor multiple Google Antigravity accounts using isolated profiles.
- View remaining percentages, lowest-quota and full-account summaries, and reset countdowns.
- Refresh manually or automatically every 3, 5, 10, 15, or 20 minutes (or a custom interval from 1 to 1440 minutes).
- Manage accounts with local labels, `Link Google` (sign-in and re-link), `Quota Details`, masked email toggle, plan badges (`Free`, `Plus`, `Pro`, `Ultra`), removal, and leftover folder cleanup.
- Switch between the full dashboard, **Floating**, and **Mini** modes.
- Optional **Close to System Tray**, **Always on Top**, and **Start with Windows** (off by default).
- English and Arabic (RTL) interface.
- Built-in **Antigravity CLI** status check with official install options when missing.

## Screenshots

Some screenshots are from earlier builds or have been edited to illustrate the interface. Minor visual differences may exist in the released version.

### Dashboard
![Dashboard](screenshots/dashboard.png)

### Accounts
![Accounts](screenshots/accounts.png)

### Floating Mode
![Floating Mode](screenshots/floating-mode.png)

### Settings (English)
![Settings (English)](screenshots/settings-en.png)

### Settings (Arabic)
![Settings (Arabic)](screenshots/settings-ar.png)

## Download

See the [GitHub Releases](https://github.com/ZakariaJalboush/AI-Quota-Monitor/releases) page for all releases.

- **Installer (v1.0.0):** [AI-QUOTA-MONITOR-1.0.0-Setup.exe](https://github.com/ZakariaJalboush/AI-Quota-Monitor/releases/download/v1.0.0/AI-QUOTA-MONITOR-1.0.0-Setup.exe)

The installer is per-user (no administrator rights required), creates a Start Menu shortcut, offers optional Desktop and **Start with Windows** options, and supports standard Windows uninstall.

## Requirements

- **64-bit Windows** (Windows 10/11).
- Standard user account (no administrator rights required).
- **Google Antigravity CLI (`agy`)** installed from the [official Antigravity page](https://antigravity.google/docs/install/).

## Permissions and Approvals

- **Antigravity CLI approval:** Asks before running the detected `agy.exe` file so only an approved executable is used. Declining keeps the app usable, but disables linking accounts and reading quotas.
- **Google sign-in (`Link Google`):** Confirms before opening your browser to sign in for a specific account label. Canceling leaves the account unlinked (or unchanged when re-linking).
- **Remove / Clean Up:** Confirms before deleting an account's local label and profile data, or removing leftover profile folders.
- **Start with Windows (optional):** Registers auto-start for your Windows user only when enabled during setup or in Settings.

## Privacy

- Account labels, settings, approvals, and cached readings stay locally on your computer.
- Each account uses its own isolated profile and does not touch your IDE or browser sessions.
- The app never sees or stores your Google password and collects no telemetry.
- Only your email address (masked by default) and plan label are read for display.

## Unsigned Installer Notice

The installer is not digitally signed. Windows SmartScreen or Smart App Control may display a security warning or block execution.
