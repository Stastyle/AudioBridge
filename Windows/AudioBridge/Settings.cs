using System;
using System.IO;
using System.Text.Json;

namespace AudioBridge
{
    /// <summary>
    /// What the app remembers between runs. Stored as JSON in %AppData%\AudioBridge\settings.json.
    /// </summary>
    public sealed class Settings
    {
        public string PhoneHost    { get; set; } = "";
        public string PhoneName    { get; set; } = "";
        public int    Port         { get; set; } = 12345;
        public int    GainPercent  { get; set; } = 70;
        public bool   MuteSpeakers { get; set; } = true;
        public bool   TrayHintShown { get; set; }

        /// <summary>
        /// Set while PC sound is redirected to VB-Cable: the playback device to give back to
        /// Windows. If the app dies without cleaning up, the next start restores it.
        /// </summary>
        public string RestoreDefaultDeviceId { get; set; } = "";

        /// <summary>This PC's own random ID (32 hex digits), created on first run.</summary>
        public string DeviceId { get; set; } = "";

        /// <summary>The phone this PC is paired with (see Pairing.cs). Empty: not paired yet.</summary>
        public string PairedPhoneId   { get; set; } = "";
        public string PairedPhoneName { get; set; } = "";

        /// <summary>The pairing key, encrypted for this Windows user (DPAPI), as base64.</summary>
        public string PairKeyProtected { get; set; } = "";

        /// <summary>
        /// Counts direction choices made on either device (see Discovery.cs). The device with
        /// the higher number made the more recent choice, and the other one follows it.
        /// </summary>
        public long ModeEpoch { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsPaired => PairedPhoneId.Length == 32 && PairKeyProtected.Length > 0;

        public void SetPairing(byte[] phoneId, string phoneName, byte[] pairKey)
        {
            PairedPhoneId    = Convert.ToHexString(phoneId).ToLowerInvariant();
            PairedPhoneName  = phoneName;
            PairKeyProtected = Convert.ToBase64String(
                System.Security.Cryptography.ProtectedData.Protect(pairKey, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            ModeEpoch = 0; // a new pair starts counting together
        }

        public void ClearPairing()
        {
            PairedPhoneId = "";
            PairedPhoneName = "";
            PairKeyProtected = "";
            ModeEpoch = 0;
        }

        /// <summary>Who this PC is and who it is paired with, for the network code.</summary>
        public Identity ToIdentity()
        {
            byte[]? peerId = null, key = null;
            if (IsPaired)
            {
                try
                {
                    peerId = Convert.FromHexString(PairedPhoneId);
                    key = System.Security.Cryptography.ProtectedData.Unprotect(
                        Convert.FromBase64String(PairKeyProtected), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                }
                catch
                {
                    // Settings copied from another user or PC: the key can't be read, so pair again.
                    peerId = null;
                    key = null;
                }
            }
            return new Identity(Convert.FromHexString(DeviceId), Environment.MachineName, peerId, key);
        }

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioBridge", "settings.json");

        public static Settings Load()
        {
            Settings? s = null;
            try
            {
                if (File.Exists(FilePath))
                    s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath));
            }
            catch { /* unreadable settings: start fresh */ }
            s ??= new Settings();

            if (s.Port < 1 || s.Port > 65535) s.Port = 12345;
            s.GainPercent = Math.Clamp(s.GainPercent, 0, 100);

            bool validId = s.DeviceId.Length == 32;
            if (validId)
            {
                try { Convert.FromHexString(s.DeviceId); } catch { validId = false; }
            }
            if (!validId)
            {
                s.DeviceId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                s.Save();
            }
            if (s.IsPaired && !s.ToIdentity().IsPaired) s.ClearPairing();
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* not being able to save settings must never break streaming */ }
        }
    }
}
