using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.Core
{
    public sealed class InviteFolder
    {
        public string Id;
        public string Label;
    }

    public sealed class InvitePeer
    {
        public string DeviceId;
        public string Name;
        public int Octet;
    }

    public sealed class InvitePayload
    {
        public int V = 1;
        public InviteFolder Folder;
        public InvitePeer Initiator;
    }

    /// <summary>
    /// The text a new member pastes to join. It is an identification, not a
    /// secret: joining still needs the initiator's approval.
    /// Format: "GSINVITE1." + base64url(JSON).
    /// </summary>
    public static class Invite
    {
        public const string Prefix = "GSINVITE1.";

        // Syncthing device IDs: eight groups of seven base32 characters.
        private static readonly Regex DeviceIdRegex = new Regex(
            @"^[A-Z2-7]{7}(-[A-Z2-7]{7}){7}$", RegexOptions.CultureInvariant);

        public static bool IsValidDeviceId(string deviceId) =>
            deviceId != null && DeviceIdRegex.IsMatch(deviceId);

        public static string Encode(InvitePayload payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            string json = JsonConvert.SerializeObject(payload);
            return Prefix + Base64UrlEncode(Encoding.UTF8.GetBytes(json));
        }

        /// <summary>Decodes invite text; throws <see cref="FormatException"/> with a user-facing reason when it is not valid.</summary>
        public static InvitePayload Decode(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("邀请码是空的。");
            string compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
            int at = compact.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
            if (at < 0) throw new FormatException("这不是 GameSyncHub 的邀请码（应以 " + Prefix + " 开头）。");
            // Take the run of base64url characters after the prefix; anything the
            // messenger wrapped around the invite ("给你：…", "复制这整段") is ignored.
            int start = at + Prefix.Length;
            int end = start;
            while (end < compact.Length && IsBase64UrlChar(compact[end])) end++;
            string body = compact.Substring(start, end - start);
            byte[] bytes;
            try { bytes = Base64UrlDecode(body); }
            catch (FormatException) { throw new FormatException("邀请码不完整或被改动过，请重新复制一遍。"); }

            InvitePayload payload;
            try { payload = JsonConvert.DeserializeObject<InvitePayload>(Encoding.UTF8.GetString(bytes)); }
            catch (Exception) { throw new FormatException("邀请码内容无法识别，请重新复制一遍。"); }

            if (payload == null || payload.Folder == null || payload.Initiator == null
                || string.IsNullOrWhiteSpace(payload.Folder.Id) || !IsValidDeviceId(payload.Initiator.DeviceId))
            {
                throw new FormatException("邀请码内容不完整，请重新复制一遍。");
            }
            return payload;
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static bool IsBase64UrlChar(char c) =>
            (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';

        private static byte[] Base64UrlDecode(string text)
        {
            if (text.Length == 0) throw new FormatException("empty");
            foreach (char c in text)
            {
                if (!IsBase64UrlChar(c)) throw new FormatException("invalid character");
            }
            string padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
                case 1: throw new FormatException("invalid length");
            }
            return Convert.FromBase64String(padded);
        }

        /// <summary>For unit tests and diagnostics.</summary>
        public static JObject ToPublicJson(InvitePayload payload) => JObject.FromObject(payload);
    }
}
