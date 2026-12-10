import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
}

// Release signing. keystore.properties is gitignored; without it the release build still runs and simply comes
// out unsigned, which is better than a build that fails on a machine that has never seen the key.
val keystoreProperties = Properties().apply {
    val file = rootProject.file("keystore.properties")
    if (!providers.gradleProperty("vibecodeTemplate").isPresent && file.exists()) file.inputStream().use { load(it) }
}

android {
    namespace = "com.vibecode.mobile"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.vibecode.mobile"
        minSdk = 26
        targetSdk = 36
        versionCode = 3
        versionName = "2.0"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    signingConfigs {
        if (keystoreProperties.containsKey("storeFile")) {
            create("release") {
                storeFile = rootProject.file(keystoreProperties.getProperty("storeFile"))
                storePassword = keystoreProperties.getProperty("storePassword")
                keyAlias = keystoreProperties.getProperty("keyAlias")
                keyPassword = keystoreProperties.getProperty("keyPassword")
                // v1 is dead weight above API 24 and its per-entry signatures are the weakest link in an APK
                // that has any. v3 adds the rotation proof that lets this key be replaced later without
                // orphaning every installed copy.
                enableV1Signing = false
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }

    buildTypes {
        release {
            // R8 in full mode: shrinks, optimises and renames. Beyond the size win it strips the app of the
            // readable class/method names that make a decompiled APK trivial to navigate, and prunes unreachable
            // code so there is less of it to inspect at all.
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            if (keystoreProperties.containsKey("storeFile")) {
                signingConfig = signingConfigs.getByName("release")
            }
        }
        debug {
            // Keeps the debug build installable next to a release one without either overwriting the other's
            // pairing - two copies of this app pointing at the same PC would otherwise share nothing but confusion.
            applicationIdSuffix = ".debug"
            versionNameSuffix = "-debug"
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
        // Not on by default in AGP 9. Needed for BuildConfig.DEBUG, which decides whether FLAG_SECURE is applied.
        buildConfig = true
    }

    packaging {
        resources {
            excludes += "/META-INF/{AL2.0,LGPL2.1}"
            // JSch and Bouncy Castle are multi-release jars; Android runs none of the versioned classes.
            excludes += "/META-INF/versions/**"
            excludes += "/META-INF/*.SF"
            excludes += "/META-INF/*.DSA"
            excludes += "/META-INF/*.RSA"
        }
    }

    androidResources {
        // The desktop personalises a built APK by overwriting this 2 KB asset in place (its PC, relay server and
        // single-use secret), so it must be STORED: a compressed entry would change length with its contents.
        noCompress += "vcenroll"
    }

    sourceSets {
        // The server the app installs on the VPS (vibecode-server.js + install.sh). One copy, shared with its
        // own Node test suite in ../server/test, packaged into the APK as assets/vps/.
        getByName("main") { assets.srcDir("../server/payload") }
    }

    testOptions {
        // The JVM tests run the real server under Node and, when configured, a real SSH server.
        unitTests.all { it.systemProperty("vibecode.repo", rootProject.projectDir.absolutePath) }
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17)
    }
}

dependencies {
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.lifecycle.runtime.ktx)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.activity.compose)
    implementation(platform(libs.androidx.compose.bom))
    implementation(libs.androidx.ui)
    implementation(libs.androidx.ui.graphics)
    implementation(libs.androidx.ui.tooling.preview)
    implementation(libs.androidx.material3)
    implementation(libs.androidx.material.icons.extended)
    implementation(libs.androidx.biometric)
    // Biometric 1.1 brings Fragment 1.2 transitively; credential confirmation uses Activity Result APIs.
    implementation("androidx.fragment:fragment-ktx:1.8.5")
    // SSH to the VPS: installing the server with the user's password, then the keystore-key tunnel. The maintained
    // JSch fork, with Bouncy Castle for X25519 / Ed25519 / ML-KEM, which Android's own providers do not all offer.
    implementation("com.github.mwiede:jsch:2.28.8")
    implementation("org.bouncycastle:bcprov-jdk18on:1.86")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
}
