# WinCal Terms of Service

Last updated December 29, 2026 · [About WinCal](https://github.com/poznik/wincal-pub) · [Privacy Policy](PRIVACY.md)

WinCal is an independent, open-source calendar app for Windows maintained by [poznik](https://github.com/poznik). These terms cover your use of WinCal and its connections to third-party services. The features available to you depend on your version of WinCal and your account permissions.

## 1. License

The [MIT License](LICENSE) allows you to use, modify, and distribute WinCal, including for commercial purposes. When distributing copies or substantial portions of the software, include the copyright notice and permission notice from the license. The full license defines your rights. These terms do not limit those rights.

The Inter typeface is licensed under the [SIL Open Font License](assets/fonts/OFL.txt). See the [third-party notices](THIRD-PARTY-NOTICES.txt) for the terms that apply to other components.

## 2. Connecting your calendars

Connect only accounts and calendars you have permission to access. When using work email or shared calendars, follow your organization’s policies, including any restrictions on storing data on personal devices.

WinCal works with Microsoft Exchange, Apple iCloud, and, in supported versions, Google Calendar. Each provider offers its service under its own terms. WinCal is not an official product of Microsoft, Apple, or Google.

To connect Google Calendar, select your Google Account and grant access in your browser. Within the permissions you grant, WinCal reads your schedule and saves changes at your request. To stop access, disconnect Google in WinCal settings. You can also revoke access in your [Google Account settings](https://myaccount.google.com/connections).

## 3. Changing events and sharing data

- Saving, moving, copying, or deleting an event may change the calendar on the server. Other users may see the change. Before confirming, check the calendar, the date, and which occurrences of a recurring event the change will affect.
- Before sending a response or notification, check the recipient and the action you selected. When copying events between calendars, make sure you have permission to share the event details with users of the destination calendar.
- Meeting links open in another app or in your browser. Check the address and the source of the link before joining a call.
- While WinCal is running, other apps running under your Windows account can read event details through a [local named pipe](docs/calendar-pipe.md) without a separate permission prompt. Hiding a calendar in WinCal does not prevent this access. The [Privacy Policy](PRIVACY.md) explains what data is available, how WinCal stores it, and how to delete it.

## 4. Sync, notifications, and updates

WinCal displays the most recent schedule it has downloaded. Changes on the server may take time to appear. Network problems, suspended access, or sync errors can leave gaps in your availability information. For important meetings, check that your calendar is up to date. If WinCal receives no confirmation that a change was saved, check your calendar directly with the provider before trying again.

Reminder delivery depends on the app running, the state of your computer, your Windows settings, and the availability of the display you selected. Set a backup reminder for critical events.

The installed version of WinCal may check for and download updates from GitHub in the background. You can manage updates under **Settings → Updates**. WinCal asks for your confirmation before installing an update.

## 5. Warranties and liability

WinCal is provided “as is” under the [MIT License](LICENSE). The authors and copyright holders do not guarantee uninterrupted or error-free operation, the availability of third-party services, or delivery of every notification. The license’s warranty disclaimer and limitation of liability apply to the extent permitted by applicable law. You retain any rights that the law does not allow you to waive.

## 6. Discontinuing use and getting support

You can disconnect your calendars and uninstall WinCal at any time. Uninstalling WinCal leaves events on your providers’ servers, does not automatically revoke permissions you granted, and may leave files on your computer. See the [Privacy Policy](PRIVACY.md) for instructions on removing local data.

This page contains the current version of these terms. You can ask questions about WinCal in [GitHub Issues](https://github.com/poznik/wincal-pub/issues). Issues are public. Keep passwords, tokens, personal information, and event details out of your posts.
