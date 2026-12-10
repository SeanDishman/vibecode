# Android to desktop relay fixture

This host runs the desktop phone bridge with one synthetic chat and a recording provider. Its bridge and test controls use Windows loopback ports 18766 and 18767. It writes disposable pairing data and a personalized APK in the output directory.

## Run the interoperability test

From the public checkout, build the Android template and start the fixture in PowerShell. Supply a disposable SSH server you control and a test account allowed to use TCP forwarding. The fixture accepts this server's host key automatically. Production setup requires confirmation.

```powershell
./scripts/Build-Mobile.ps1
$env:VIBECODE_RELAY_FIXTURE = Join-Path $env:TEMP ([guid]::NewGuid().ToString())
$env:VIBECODE_TEST_RELAY = Read-Host 'Disposable test login (user:password@host:port)'
dotnet run --project tests/VibeCode.PhoneAndroidFixture -c Release -- $env:VIBECODE_RELAY_FIXTURE
```

In a second shell, set `VIBECODE_RELAY_FIXTURE` to that same folder. Run the following from the repository root, using the Gradle distribution downloaded by the build script.

```powershell
$gradle = Get-ChildItem artifacts/gradle/gradle-*/bin/gradle.bat | Select-Object -First 1
& $gradle.FullName -p mobile/VibeCodeMobile :app:testDebugUnitTest --tests '*DesktopRelayTest' --rerun
```

The test reads the enrollment from a desktop-generated APK, opens the Android SSH tunnel, checks both comparison codes, approves the request through the pinned local fixture controls, and sends a signed message to the test chat. It also checks that the enrollment cannot be claimed again. Stop the fixture with Ctrl+C and discard its files and temporary server after the run.
