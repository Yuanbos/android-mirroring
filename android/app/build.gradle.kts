import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "org.example.androidmirroring.agent"
    compileSdk = 36

    defaultConfig {
        applicationId = "org.example.androidmirroring.agent"
        minSdk = 26
        targetSdk = 36
        versionCode = 16
        versionName = "0.10.6"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}
