using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace GameSyncHub.Core
{
    /// <summary>
    /// A message in the control folder: an offer to sync ("offer") or the
    /// answer to one ("ack"). Each file is written by exactly one computer,
    /// so the folder never sees conflicting copies.
    /// </summary>
    public sealed class ControlMessage
    {
        [JsonProperty("v")] public int Version = 1;
        [JsonProperty("type")] public string Type;          // "offer" | "ack"
        [JsonProperty("id")] public string Id;              // offer: its id
        [JsonProperty("offer")] public string Offer;        // ack: the id of the offer answered
        [JsonProperty("from")] public string From;          // device id of the writer
        [JsonProperty("fromName")] public string FromName;
        [JsonProperty("time")] public DateTime TimeUtc;
        [JsonProperty("initial")] public bool Initial;      // offer: first delivery to the listed targets
        [JsonProperty("targets")] public string[] Targets = new string[0];
        [JsonProperty("result")] public string Result;      // ack: "accepted" | "declined"
        /// <summary>File the message was read from (not part of the JSON).</summary>
        [JsonIgnore] public string FileName;
    }

    /// <summary>
    /// File names and JSON shapes of the control folder, plus strict parsing:
    /// a file is only accepted when its name, its type and its ids agree, so
    /// nothing unexpected can end up in a path or in the UI.
    /// </summary>
    public static class ControlChannel
    {
        public const string OfferPrefix = "offer-";
        public const string AckPrefix = "ack-";
        public const string Accepted = "accepted";
        public const string Declined = "declined";

        private const int MaxNameLength = 64;
        private const int MaxTargets = 50;

        private static readonly Regex FileNameRegex = new Regex(@"^(offer|ack)-[A-Za-z0-9-]{8,160}\.json$", RegexOptions.CultureInvariant);
        private static readonly Regex OfferIdRegex = new Regex(@"^[a-f0-9]{6,20}-[A-Z2-7]{7}$", RegexOptions.CultureInvariant);
        private static readonly Regex DeviceIdRegex = new Regex(@"^[A-Z2-7]{7}(-[A-Z2-7]{7}){7}$", RegexOptions.CultureInvariant);

        /// <summary>Id of the control folder that belongs to a data folder.</summary>
        public static string FolderIdFor(string dataFolderId) => dataFolderId + "-hub";

        public static string ShortId(string deviceId) =>
            string.IsNullOrEmpty(deviceId) ? "" : deviceId.Length <= 7 ? deviceId : deviceId.Substring(0, 7);

        public static string NewOfferId(string ownDeviceId) =>
            DateTime.UtcNow.Ticks.ToString("x", CultureInfo.InvariantCulture) + "-" + ShortId(ownDeviceId);

        public static string OfferFileName(string offerId) => OfferPrefix + offerId + ".json";

        public static string AckFileName(string offerId, string deviceId) => AckPrefix + offerId + "-" + ShortId(deviceId) + ".json";

        public static string SerializeOffer(string offerId, string from, string fromName, bool initial, string[] targets)
        {
            return JsonConvert.SerializeObject(new ControlMessage
            {
                Type = "offer",
                Id = offerId,
                From = from,
                FromName = CleanName(fromName),
                TimeUtc = DateTime.UtcNow,
                Initial = initial,
                Targets = targets ?? new string[0],
            });
        }

        public static string SerializeAck(string offerId, string from, string fromName, bool accepted)
        {
            return JsonConvert.SerializeObject(new ControlMessage
            {
                Type = "ack",
                Offer = offerId,
                From = from,
                FromName = CleanName(fromName),
                TimeUtc = DateTime.UtcNow,
                Result = accepted ? Accepted : Declined,
            });
        }

        /// <summary>
        /// Parses one control file. Returns null for anything that is not a
        /// well-formed offer or ack whose file name matches its content.
        /// </summary>
        public static ControlMessage Parse(string fileName, string json)
        {
            if (string.IsNullOrEmpty(fileName) || string.IsNullOrEmpty(json)) return null;
            Match name = FileNameRegex.Match(fileName);
            if (!name.Success) return null;
            string kind = name.Groups[1].Value;
            ControlMessage message;
            try { message = JsonConvert.DeserializeObject<ControlMessage>(json); }
            catch (JsonException) { return null; }
            if (message == null || message.Version != 1 || message.Type != kind) return null;
            if (message.From == null || !DeviceIdRegex.IsMatch(message.From)) return null;
            message.FromName = CleanName(message.FromName);
            if (message.TimeUtc == default(DateTime)) return null;
            if (message.TimeUtc.Kind != DateTimeKind.Utc) message.TimeUtc = DateTime.SpecifyKind(message.TimeUtc, DateTimeKind.Utc);
            if (kind == "offer")
            {
                if (message.Id == null || !OfferIdRegex.IsMatch(message.Id) || fileName != OfferFileName(message.Id)) return null;
                if (message.Targets == null) message.Targets = new string[0];
                if (message.Targets.Length > MaxTargets) return null;
                foreach (string target in message.Targets)
                {
                    if (target == null || !DeviceIdRegex.IsMatch(target)) return null;
                }
            }
            else
            {
                if (message.Offer == null || !OfferIdRegex.IsMatch(message.Offer) || fileName != AckFileName(message.Offer, message.From)) return null;
                if (message.Result != Accepted && message.Result != Declined) return null;
            }
            message.FileName = fileName;
            return message;
        }

        /// <summary>Display name from another computer: line breaks and other control characters become spaces, length is capped.</summary>
        private static string CleanName(string name)
        {
            if (name == null) return "";
            char[] chars = name.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (char.IsControl(chars[i])) chars[i] = ' ';
            }
            string cleaned = new string(chars);
            while (cleaned.IndexOf("  ", StringComparison.Ordinal) >= 0) cleaned = cleaned.Replace("  ", " ");
            cleaned = cleaned.Trim();
            return cleaned.Length <= MaxNameLength ? cleaned : cleaned.Substring(0, MaxNameLength).TrimEnd();
        }
    }
}
