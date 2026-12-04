# Android native dependencies

The Android host needs Android/Bionic binaries. The Linux ARM64 libraries in the
desktop NuGet packages use glibc and cannot be copied into an APK.

The .NET 11 APK build uses JDK 21 and Android SDK Platform 37.0. If the SDK
manager reports that `platforms;android-37` is missing, install
`platforms;android-37.0` and `build-tools;37.0.0`.

`build-native.py` builds the pinned blst, secp256k1 and libsodium sources for
`arm64-v8a`, Android API 26 and newer. It checks the repository's managed package
pins, all 135 imported native symbols, ELF architecture, system dependencies and
16 KB segment alignment. Sources are fetched by immutable Git commit; the build
does not update package versions or the shared NuGet cache.

On Windows, install Python 3, Git for Windows, CMake, Ninja and
[Android NDK r30 (30.0.16248370)](https://developer.android.com/ndk/downloads).
CMake and Ninja bundled with Visual Studio also work. Keep build scratch outside
the repository and use a path without spaces:

```powershell
python tools/LightClient/android/build-native.py `
  --ndk C:/Temp/android-ndk-r30 `
  --cmake C:/tools/cmake/bin/cmake.exe `
  --ninja C:/tools/ninja.exe `
  --bash "C:/Program Files/Git/bin/bash.exe" `
  --work-dir C:/Temp/lc-android-native `
  --output src/Nethermind/artifacts/android-native/arm64-v8a
```

The output contains `libblst.so`, `libsecp256k1.so`, `libsodium.so`, their license
texts and a `native-build.json` manifest with source revisions and binary hashes.
Include the three libraries as Android native libraries for ABI `arm64-v8a` and
retain the license texts in the application distribution. The source and symbol
pins live in `native-lock.json`; revalidate them when changing managed packages.

The pinned BLS binding also needs a loader adjustment: Android identifies itself
as `ANDROID`, and the desktop binding's resolver rejects it before normal library
loading. `prepare-bls.py` builds the exact pinned binding sources with one Android
branch in that resolver. It retains the managed assembly identity and all
cryptographic code and interop signatures. Use this assembly only in the Android
application's runtime packaging; desktop package resolution remains unchanged.

```powershell
python tools/LightClient/android/prepare-bls.py `
  --work-dir C:/Temp/lc-android-bindings `
  --output src/Nethermind/artifacts/android-native/managed
```

## MsQuic and libp2p

Use [Microsoft MsQuic v2.6.4](https://github.com/microsoft/msquic/tree/4504c53564948c8075d6854a08c77e574c5cd3f9)
with the bundled OpenSSL backend. On Linux with PowerShell, CMake, a C/C++
toolchain, make, Perl and the Linux Android NDK, build the upstream source:

```sh
git clone --branch v2.6.4 --depth 1 --recurse-submodules --shallow-submodules https://github.com/microsoft/msquic.git
cd msquic
export ANDROID_NDK_LATEST_HOME=/path/to/linux/android-ndk
pwsh ./scripts/build.ps1 -Platform android -Arch arm64 -Config Release -Tls openssl
```

Copy the real `libmsquic.so` from the build's `artifacts` directory, dereferencing
any symlink, to `src/Nethermind/artifacts/android-native/arm64-v8a/libmsquic.so`.
Include `LICENSE` from MsQuic and `submodules/openssl/LICENSE.txt` in the
`arm64-v8a/licenses` directory as `msquic.txt` and `msquic-openssl.txt`. Use an
Android AArch64 ELF with only Bionic system dependencies and 16 KB load segment
alignment. The upstream build targets Android API 29.

Build the Android variant of the pinned libp2p QUIC assembly alongside the BLS
binding. Both endpoints still require libp2p peer identity certificates. The
listener disables TLS hostname matching because SNI identifies the server, and
the libp2p callback authenticates the client's peer identity. This also avoids
the .NET OpenSSL hostname check on Android. [Runtime issue](https://github.com/dotnet/runtime/issues/111019)

```powershell
python tools/LightClient/android/prepare-quic.py `
  --work-dir C:/Temp/lc-android-bindings `
  --output src/Nethermind/artifacts/android-native/managed
```

The build and symbol checks do not execute ARM64 code. Before reporting a working
mobile client, run cryptographic verification, P2P startup and balance proofs on
the phone. No remote balance fallback is provided by these scripts.

Sources: [blst binding](https://github.com/NethermindEth/blst-bindings/tree/989fb662c22c59de49e11c5e0f019ac0ae80d9b2),
[secp256k1 binding](https://github.com/NethermindEth/secp256k1-bindings/tree/c54703f1791ab8d36245cb0b1bac24923f6ac321),
[libsodium Android build](https://github.com/jedisct1/libsodium/blob/9511c982fb1d046470a8b42aa36556cdb7da15de/dist-build/android-build.sh),
[libp2p QUIC](https://github.com/NethermindEth/dotnet-libp2p/tree/4c63a35cc4fd29f522e8627f403a774f1765f37b/libp2p/Libp2p.Protocols.Quic),
[.NET platform detection](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Private.CoreLib/src/System/OperatingSystem.cs).
