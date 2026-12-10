# Android companion

The Android companion reaches your Windows desktop through a Linux SSH server you control. The desktop makes an outbound connection and the phone connects to the same server. VibeCode keeps the desktop bridge on loopback and pins the desktop's TLS certificate inside the tunnel.

## Connect a phone

1. Use a Linux server with OpenSSH, a reachable SSH port and an account allowed to use TCP forwarding. An ordinary user account with a writable home directory is sufficient.
2. Open **Phone** in VibeCode on the desktop. Under **Your server**, enter the address, SSH username and either a password or key file. Choose **Connect the server** and compare the displayed host-key fingerprint with your server's fingerprint before confirming it.
3. Choose **Generate the app**. Transfer the personalized APK to that phone and install it. Each phone gets its own APK.
4. Open the app. Compare the code on the phone with the code displayed on the desktop and approve the matching request. Keep VibeCode running and the PC awake while accessing it from the phone.

### Upgrade from direct pairing

Update the desktop first, configure the relay, then generate and install a new personalized APK for each phone. The earlier direct-pairing APK has no relay address or tunnel key. If you use **LAN Share** to transfer the APK, the QR link is for downloading the installer. Chat traffic uses the relay.

## Build a template for the desktop

Install JDK 17 or 21 and Android SDK platform 36. Select the JDK using `JAVA_HOME` and the SDK using `ANDROID_HOME` or an untracked local `local.properties` file.

From the repository root:

```powershell
powershell -NoProfile -File scripts/Build-Mobile.ps1
```

This builds an unsigned release APK and copies it to the desktop's ignored build assets. Template builds ignore local signing properties. The desktop signs personalized copies with an identity generated for that desktop. The source enrollment asset must remain exactly 2,048 bytes, space-padded, with the single boolean `configured` set to `false`. The publish script validates the template before embedding it.

## Sign an installable generic app

Create a signing key and an untracked `VibeCodeMobile/keystore.properties` file with your own values:

```properties
storeFile=/path/to/your/release-key.jks
storePassword=your-local-password
keyAlias=your-key-alias
keyPassword=your-local-password
```

After running the template build once, use its cached Gradle distribution from the repository root.

```powershell
$gradle = Get-Item artifacts/gradle/gradle-*/bin/gradle.bat | Select-Object -First 1
& $gradle.FullName -p mobile/VibeCodeMobile :app:assembleRelease
```

The Android project also supports an installed Gradle matching `gradle/wrapper/gradle-wrapper.properties`. Running `gradle wrapper` from `mobile/VibeCodeMobile` generates the local JAR for the standard `gradlew` launchers. Signing keys and personalized enrollment data belong outside Git.
