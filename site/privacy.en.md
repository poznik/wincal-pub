# WinCal Privacy Policy

Last updated December 29, 2026

[WinCal](https://github.com/poznik/wincal-pub) is a Windows desktop app that combines calendars on your computer. You choose which accounts to connect. WinCal communicates directly with your calendar providers. It does not upload your schedule to a server operated by the developer.

**Before connecting a calendar, be aware that other apps running under your Windows account can read meeting details through WinCal, including events on hidden calendars.** The sharing section below explains what they can read and how to limit access.

This policy covers WinCal builds from [poznik](https://github.com/poznik). Version 1.5.2 supports Exchange and iCloud. The Google Calendar sections apply to builds that offer the option to connect Google, including version 1.9.0.

## Google Calendar access and use

When you connect Google, you sign in on Google's website in your browser and choose whether to grant access. WinCal receives an authorization code and exchanges it for an access token and a refresh token. You do not enter your Google password in WinCal. The refresh token lets WinCal sync in the background between sessions. WinCal uses your primary calendar ID, usually your email address, to identify the connected account.

WinCal requests two [Google Calendar API permissions](https://developers.google.com/workspace/calendar/api/auth).

| Permission | What WinCal does with this access |
|---|---|
| `https://www.googleapis.com/auth/calendar.calendarlist.readonly` | Reads the calendars you subscribe to, including their IDs, names, colors and your access rights. WinCal uses this information to identify your primary calendar, display the calendar list and determine which actions are available. |
| `https://www.googleapis.com/auth/calendar.events` | Reads events to display your schedule, search meetings, find free time, detect conflicts and show reminders. At your request, WinCal creates, edits or deletes your own one-time events without guests on calendars you can edit. |

WinCal can read events on shared calendars and calendars hidden in Google Calendar when your account has access. In WinCal, Google invitations, recurring events and all-day events are read-only. Connecting Google does not automatically copy events to Exchange or iCloud.

## Data WinCal collects and why

The information available depends on the provider and your permissions. For Google Calendar, Exchange and iCloud, WinCal processes the following data on your computer.

| Data | Purpose |
|---|---|
| Calendar and event IDs, names, colors and permissions | Match events to calendars, sync updates and show available actions |
| Event title, description, location, dates, time zone, recurrence, availability, reminders and links | Display and search schedules, check for conflicts, send reminders and open meeting links |
| Organizer and attendee names, email addresses and response status | Show meeting details, find events by person and handle invitations where supported |
| Window, display, calendar and notification preferences, sync results and errors | Remember settings, avoid duplicate notifications and diagnose problems |

For Exchange and iCloud, WinCal also uses the server address, username and credentials for the connection and background sync.

## Google API data and Limited Use

The [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy), including its Limited Use requirements, governs WinCal's use and transfer of data received from Google APIs. WinCal uses Google data for the calendar features described here. The sharing rules below apply to Google Calendar data as well as data from other providers.

WinCal does not sell calendar data or use it for advertising, credit assessments or training AI models. The developer does not receive automatic reports containing your meeting details.

## Who can receive your data

- **Calendar providers.** WinCal sends sync requests and edits to the relevant provider. For example, saving a Google event sends the changes to Google Calendar. Other people with access to a shared calendar may see your edits. Check the recipient, destination calendar and notification options before responding to an invitation or moving or copying an event.
- **Apps on your computer.** Since version 1.5.0, WinCal automatically opens a read-only [Windows named pipe](docs/calendar-pipe.md) at startup. Apps on the same computer running under your Windows account can request calendar and event IDs, calendar names, meeting titles and times, availability, response status, attendee names and email addresses, and call links without a separate prompt. This includes hidden calendars. The pipe excludes event descriptions, passwords and tokens. Other apps may keep their own copies.
- **Windows and other apps.** Notifications can show the event title and time. If notifications are enabled and a WinCal card cannot appear, WinCal may send a Windows notification that remains in Notification Center. Opening a call link sends its address to your browser or calling app. Copied information may remain in Windows clipboard history.
- **Update services.** When checking for updates, WinCal sends its version to GitHub. GitHub also receives network information such as your IP address. These requests exclude calendar content. The installer may download WebView2 from Microsoft. You can control update checks in **Settings → Updates**.

In version 1.5.2, marking an event private may leave details visible in notifications and through the pipe. Version 1.9.0 hides these details for events the provider marks private. To apply screen privacy settings to the pipe in version 1.9.0, select **Privacy → Hide from other apps too** («Приватность → Скрывать и для других программ») and choose a privacy mode. Hiding a calendar in the sidebar alone does not restrict access. Exiting WinCal completely closes the pipe.

## Storage, retention and security

WinCal uses HTTPS to exchange tokens with Google and transfer calendar data to and from the Google Calendar API. WinCal stores local files under `%LOCALAPPDATA%\WinCal` in your Windows profile. The following retention rules also apply to Google Calendar data.

| Data | Where and how long WinCal keeps it |
|---|---|
| Calendar events and search index | In memory while WinCal runs. WinCal reloads your schedule at the next launch. Some event data can remain in change history and reminders. |
| Credentials and Google refresh token | In `credentials.dat`, protected for the current Windows user with the Windows Data Protection API (DPAPI), until you replace the credentials, disconnect the account or delete the file. |
| Change history in supported versions | In `changes.dat`, protected by DPAPI. The feed shows up to 300 changes from the past seven days. The file also holds data for comparing calendar snapshots and can remain on disk after you exit. |
| Local reminders and notification records | WinCal stores event keys and times. It removes reminders when they fire, when you cancel them or when it clears expired entries. It retains up to 500 processed notification keys across sessions to avoid repeats. |
| Settings, logs and WebView2 profile | Some files are in plain text. WinCal rotates logs as they fill up. Settings and the browser component's profile may remain until you clear local app data. |

Version 1.5.2 logs may contain event titles and times, IDs and invitation responses. Upgrading WinCal does not clear old logs. If you manually created a `.env` file for setup or troubleshooting, it may contain plain text passwords. Secure and remove it separately.

DPAPI protection is tied to your Windows account. Restrict access to that account and run only apps you trust.

## Revoke access and delete your data

1. To disconnect Google in WinCal, open **Settings → Calendars → Google Calendar → Disconnect** and confirm. To revoke access at Google, open [Google Account connections](https://myaccount.google.com/connections), select WinCal and remove its access.
2. To disconnect Exchange or iCloud while another provider remains connected, clear the relevant credentials in Settings and save. You can also revoke the iCloud app-specific password in your Apple Account.
3. To stop background sync and close the named pipe, exit WinCal from the Windows notification area. Closing the window may only hide the app.
4. To erase **all local WinCal data for every connected account**, exit WinCal completely and delete `%LOCALAPPDATA%\WinCal`. This removes settings, saved credentials, local reminders, history and logs. Uninstalling WinCal alone leaves this folder in place.
5. If needed, separately clear Windows notifications, clipboard history and copies kept by other apps or backup tools.

Disconnecting an account or clearing local data leaves events on the calendar provider's servers. Each provider applies its own retention policy.

## Contact and policy updates

For questions about access to Google data, use the support email shown on the Google consent screen. For general questions, use [WinCal issues on GitHub](https://github.com/poznik/wincal-pub/issues). Issues are public. Keep meeting details, personal addresses, settings files, passwords, tokens and unredacted logs out of public posts.

Updates to this policy appear on this page with a revised date. See also the [WinCal Terms of Service](TERMS.md).
