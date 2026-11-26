# R8 rules for the release build of AudioBridge.
#
# No keep rules are needed for the app's own code:
#   - nothing in com.audiobridge is looked up by name (no reflection, no serialization library,
#     no JNI, no WebView JavaScript interface);
#   - MainActivity and AudioBridgeService are named in AndroidManifest.xml, and AAPT generates
#     the keep rules for manifest components by itself;
#   - X25519.java only uses java.math.BigInteger and java.security.SecureRandom, and Protocol.kt
#     only uses javax.crypto ("AES/GCM/NoPadding", "HmacSHA256"). Those are platform classes:
#     they are not part of the APK, so R8 neither shrinks nor renames them;
#   - Compose, AndroidX and kotlinx-coroutines ship their own consumer rules inside their AARs/JARs.
#
# If a library that uses reflection is added later (JSON serialization, for example), its keep
# rules go here.

# Keep file names and line numbers so that crash stack traces from the release build can be read
# (Play Console deobfuscates them with app/build/outputs/mapping/release/mapping.txt, which is
# embedded in the .aab automatically).
-keepattributes SourceFile,LineNumberTable
-renamesourcefileattribute SourceFile
