# Cloudcore Uninstaller

A Windows 10/11 WPF utility for removing traditional desktop applications, MSI packages, Microsoft Store packages, and removable built-in Appx packages. After the registered uninstaller finishes, the app can scan a limited set of known locations and quarantine app-specific leftovers.

## Batch uninstall and cleanup

In **Installed apps**, tick the **Pick** boxes before **Application** to build a batch. Marks stay selected while you search. With no marked apps, Ctrl picks individual rows and Shift selects a range. The list shows each app's available Windows icon and uses a default icon when the original is unavailable. Choose **Uninstall selected** and confirm the apps and removal scope. The uninstallers run one at a time. With **Scan leftovers after uninstall** enabled, results from successful removals appear together in **Leftover review**. Select the items to clean and choose **Quarantine selected**. Shared matches appear once with all matching app names and stay unchecked for review.

Open **About** in the title bar for the app version, the CloudCoreSoft publisher website and the developer signature.

Click **Installed / updated** to sort by the date reported by Windows. Updates or repairs can replace an app's original installation date. A dash indicates that Windows did not report a date.

## Force uninstall and direct deletion

Select a desktop app with a broken or missing uninstaller and choose **Force uninstall…**. The scan lists candidate files, folders, Registry keys and the app's Installed apps entry. All items start unchecked. Choose the targets and select **Review force removal…** to see the exact paths before confirming. A selected folder includes its contents, and a selected Registry key includes its values and subkeys. The app's uninstall entry is removed only if it was selected and the other selected cleanup steps succeeded.

You can also choose **Delete permanently…** from a regular **Leftover review**. This path deletes the originals directly and creates no quarantine copy or Registry backup. The existing **Quarantine selected** action remains available when you want the option to restore.

For desktop entries, including MSI apps, Force Uninstall is manual cleanup. Shared Windows locations, protected entries and linked targets are blocked. Manual cleanup does not repair Windows Installer registration or discover every possible component.

For removable Store and Windows built-in packages, **Force uninstall…** previews the exact package registrations in the selected scope. It then asks Windows to remove each listed user registration separately. Enable the all-users checkbox to include other accounts and review any matching provisioning entries for future users. The tool rechecks that the requested registrations and provisioning entries are gone. Windows-protected packages and shared frameworks remain blocked.

The **Uninstall** button next to an app's Status opens confirmation for that row. Use the bottom button for batch uninstall.

For Store apps, **Status** identifies packages installed for **This account**, installed for **Other accounts**, or **Provisioned** for new accounts. The confirmation dialog lets you explicitly enable all-accounts removal when needed. A package that has already disappeared from the selected scope is counted separately and the list refreshes after the attempt.

Enable **Show hidden and system apps** to find desktop apps that their installer hid from the standard Windows list. When a hidden component has a registered uninstaller, **Uninstall** runs it normally. Hidden components can be shared dependencies, so their removal uses the registered uninstaller and skips manual or leftover cleanup. Windows-protected packages, shared Appx frameworks and entries marked `NoRemove` remain disabled.

## Safety model

- Uninstall always uses the application's registered uninstaller or Windows Appx removal API.
- The leftover scan checks direct children of Program Files, ProgramData, Local AppData, Roaming AppData, and app-specific registry locations. It does not perform an unrestricted full-disk search.
- Exact matches are preselected. Partial matches are labelled **Review** and stay unchecked.
- Windows folders, shared roots, the protected `WindowsApps` package store, and shared registry parents are blocked from file cleanup.
- Files/folders are moved to quarantine. Registry keys are exported to `.reg` before removal.
- The **Quarantine & restore** tab can restore an item without overwriting an existing path.
- Protected/non-removable packages and desktop entries without an uninstall command cannot be force-removed.

The application requests administrator access when launched because HKLM, Program Files, and all-user Appx operations require it.

## Run a development build

From the application directory with the .NET 10 SDK:

```powershell
dotnet run --project .\WindowsAppsUninstaller.csproj -c Release
```

## Install or run on Windows x64

- **Setup EXE** installs the app and adds a Start menu shortcut. It downloads and verifies the Microsoft .NET Desktop Runtime only when the PC needs it.
- **MSI** installs the app on a PC with .NET Desktop Runtime 10.0.15 or a later .NET 10 patch already available.
- **Portable EXE** runs directly on a PC with the same .NET Desktop Runtime installed.

Run `CloudcoreUninstaller-Setup-1.5.4-x64.exe` to install or upgrade Windows Apps Uninstaller. Setup registers the new **Cloudcore Uninstaller** name in Start and **Installed apps**. The app is installed in `C:\Program Files\CloudCoreSoft\Cloudcore Uninstaller`. The portable download is `CloudcoreUninstaller.exe`.

## Build the portable EXE and installers

```powershell
powershell -ExecutionPolicy Bypass -File .\Build.ps1
```

The script uses the .NET 10 SDK and restores WiX 6. Output is written to `artifacts\release-<version>-x64` by default. Pass `-OutputDirectory` to choose another location.

## Data locations

Cleanup history, registry backups, quarantined items, and the audit log keep their original location so they are available after upgrading:

```text
%LOCALAPPDATA%\CloudCoreSoft\Windows Apps Uninstaller
```

To free disk space, select backups in **Quarantine & restore** (use Ctrl or Shift to select multiple rows), then choose **Review permanent deletion**. The review shows each backup and its estimated file size. **Delete permanently** removes the selected files, folders and `.reg` backups from quarantine without sending them to the Recycle Bin. History keeps a record of the deletion, and a deleted backup cannot be restored. Registry backup deletion only removes the exported `.reg` file.

## Important limitations

- Some Windows components are protected by servicing and cannot or should not be removed.
- Vendor uninstallers decide whether an uninstall is successful; a non-zero exit code is reported.
- A locked file may require closing the related application or restarting Windows before cleanup.
- File-name matching cannot prove ownership. Always review every proposed path and registry key.
