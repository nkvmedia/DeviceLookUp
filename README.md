# Device Lookup

Windows tool for IT service desks: look up model and warranty for **Lenovo** and **Dell** devices by serial number / service tag. Single lookup, bulk CSV, and barcode scan mode.

## Install (users)

1. Open the latest [Release](https://github.com/nkvmedia/DeviceLookUp/releases/latest).
2. Download `DeviceLookup-win-Setup.exe` (installs for your user, no admin rights) or `DeviceLookup-win-Portable.zip` (unzip anywhere and run).
3. Nothing else needs installing: the .NET runtime is bundled.

The app checks for updates when it starts. When one is available, an **Update** button appears in the sidebar; click it and the app restarts into the new version.

## Dell on main (1.2.0 beta 1)

The current stable 1.1.0 download still requires TechDirect. The preview adds Dell Command | Warranty for seven-character service tags. It has not yet been validated against live customer warranties.

1. In Settings choose **Prepare Dell** once if the utility is missing. This downloads Dell's [6.6.1 package](https://www.dell.com/support/home/en-us/drivers/driversdetails?driverid=5ft6f) from Dell, verifies the package and inner setup SHA-256, then requests an administrative image under local app data. Use this only if you accept Dell's license. An existing Dell Command installation is detected automatically. Windows policies or missing permissions may prevent extraction.
2. Keep Automatic selected or choose Dell Command to use it exclusively for Dell. Enter a tag, scan it, or import a mixed CSV. The app batches up to 100 distinct Dell tags per invocation. Dell receives tags for warranty retrieval. Temporary input and output are removed after the process finishes. Dell may keep its own logs.
3. Check model, plan and coverage dates against your inventory. The latest ending coverage is displayed. The app does not assume a five-year term or invent a product image. Missing report rows are retryable errors. Bulk export includes visible rows only.

For a separate Windows preparation check run `dotnet run --project tests/DeviceLookup.Tests -c Release -- --prepare-dell`. This downloads the package if needed. The default tests use synthetic data.

### Optional TechDirect API

Automatic uses the API if credentials are configured. Select API only to require credentials.

1. Sign in at tdm.dell.com (business account).
2. Services, Get support and replace parts, APIs, **Request API Key**, project type **Warranty**.
3. When approved, paste the Client ID and Client Secret in **Settings** and press **Test API Connection**.

The secret is stored encrypted (Windows DPAPI) for your Windows account only.

## Releasing a new version (maintainer)

```
git tag v1.2.0
git push origin v1.2.0
```

GitHub Actions builds, tests, packages and publishes the release. Installed apps pick it up automatically.

## Project layout

| Folder | What it is |
| --- | --- |
| `src/DeviceLookup.Core` | All logic: Lenovo and Dell lookups, CSV, cache, view models. No WPF, so it is fully unit tested. |
| `src/DeviceLookup` | The WPF app: theme, screens, updater. |
| `tests/DeviceLookup.Tests` | Test runner. `dotnet run --project tests/DeviceLookup.Tests` |

### Checking the UI against the design

`DeviceLookup.exe --screenshots <folder>` renders every screen with sample data to PNG files. The **Build** workflow does this on every push and attaches them as the `ui-screenshots` artifact.
