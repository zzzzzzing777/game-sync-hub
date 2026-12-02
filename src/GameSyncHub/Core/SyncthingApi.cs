using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.Core
{
    public sealed class SyncthingApiException : Exception
    {
        public int StatusCode { get; }
        public string Body { get; }

        public SyncthingApiException(int status, string body, string context)
            : base(context + " 返回 HTTP " + status + (string.IsNullOrWhiteSpace(body) ? "" : "：" + Truncate(body, 300)))
        {
            StatusCode = status;
            Body = body ?? "";
        }

        private static string Truncate(string text, int max)
        {
            text = text.Trim();
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }
    }

    /// <summary>
    /// Thin wrapper over the REST API of the bundled Syncthing (verified against v2.1.7).
    /// Config objects travel as JObject/JArray so fields this app does not know
    /// about survive read-modify-write cycles.
    /// </summary>
    public sealed class SyncthingApi : IDisposable
    {
        private readonly HttpClient _http;

        public string BaseUrl { get; }
        public string ApiKey { get; }
        public string GuiUrl => BaseUrl + "/";

        public SyncthingApi(string baseUrl, string apiKey)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentNullException(nameof(baseUrl));
            BaseUrl = baseUrl.TrimEnd('/');
            ApiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
            _http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            _http.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        }

        public void Dispose() => _http.Dispose();

        private async Task<string> SendAsync(HttpMethod method, string path, string json)
        {
            HttpRequestMessage request = new HttpRequestMessage(method, BaseUrl + path);
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using (HttpResponseMessage response = await _http.SendAsync(request).ConfigureAwait(false))
            {
                string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new SyncthingApiException((int)response.StatusCode, text, method.Method + " " + path);
                return text;
            }
        }

        private static string Esc(string value) => Uri.EscapeDataString(value ?? "");

        // ---- system -------------------------------------------------------

        /// <summary>True when an instance answers with the configured API key.</summary>
        public bool TryPing()
        {
            try
            {
                return SendAsync(HttpMethod.Get, "/rest/system/ping", null).GetAwaiter().GetResult().Contains("pong");
            }
            catch
            {
                return false;
            }
        }

        public JObject GetSystemStatus() => JObject.Parse(SendAsync(HttpMethod.Get, "/rest/system/status", null).GetAwaiter().GetResult());

        public string GetOwnDeviceId() => (string)GetSystemStatus()["myID"];

        public bool RequiresRestart()
        {
            try
            {
                JObject result = JObject.Parse(SendAsync(HttpMethod.Get, "/rest/config/restart-required", null).GetAwaiter().GetResult());
                return (bool?)result["requiresRestart"] == true;
            }
            catch (SyncthingApiException)
            {
                // Older/newer builds may not expose the endpoint; the caller
                // then simply keeps the running instance.
                return false;
            }
        }

        public void Shutdown()
        {
            try { SendAsync(HttpMethod.Post, "/rest/system/shutdown", "").GetAwaiter().GetResult(); }
            catch (SyncthingApiException) { /* the process may drop the connection while exiting */ }
        }

        public void PauseDevice(string deviceId) => SendAsync(HttpMethod.Post, "/rest/system/pause?device=" + Esc(deviceId), "").GetAwaiter().GetResult();

        public void ResumeDevice(string deviceId) => SendAsync(HttpMethod.Post, "/rest/system/resume?device=" + Esc(deviceId), "").GetAwaiter().GetResult();

        public JArray GetEvents(long sinceId, string types)
        {
            string path = "/rest/events?since=" + sinceId + "&timeout=0";
            if (!string.IsNullOrEmpty(types)) path += "&events=" + Uri.EscapeDataString(types);
            return JArray.Parse(SendAsync(HttpMethod.Get, path, null).GetAwaiter().GetResult());
        }

        // ---- devices ------------------------------------------------------

        public JArray GetDevices() => JArray.Parse(SendAsync(HttpMethod.Get, "/rest/config/devices", null).GetAwaiter().GetResult());

        public JObject GetDevice(string deviceId)
        {
            try { return JObject.Parse(SendAsync(HttpMethod.Get, "/rest/config/devices/" + Esc(deviceId), null).GetAwaiter().GetResult()); }
            catch (SyncthingApiException ex) when (ex.StatusCode == 404) { return null; }
        }

        /// <summary>Creates the device when it does not exist yet, otherwise replaces it.</summary>
        public void SaveDevice(JObject device)
        {
            string id = (string)device["deviceID"];
            if (GetDevice(id) == null)
            {
                try
                {
                    SendAsync(HttpMethod.Post, "/rest/config/devices", device.ToString()).GetAwaiter().GetResult();
                    return;
                }
                catch (SyncthingApiException ex) when (ex.StatusCode == 409 || ex.StatusCode == 422) { /* fall through to PUT */ }
            }
            SendAsync(HttpMethod.Put, "/rest/config/devices/" + Esc(id), device.ToString()).GetAwaiter().GetResult();
        }

        public void DeleteDevice(string deviceId)
        {
            try { SendAsync(HttpMethod.Delete, "/rest/config/devices/" + Esc(deviceId), null).GetAwaiter().GetResult(); }
            catch (SyncthingApiException ex) when (ex.StatusCode == 404) { /* already gone */ }
        }

        // ---- folders ------------------------------------------------------

        public JArray GetFolders() => JArray.Parse(SendAsync(HttpMethod.Get, "/rest/config/folders", null).GetAwaiter().GetResult());

        public JObject GetFolder(string folderId)
        {
            try { return JObject.Parse(SendAsync(HttpMethod.Get, "/rest/config/folders/" + Esc(folderId), null).GetAwaiter().GetResult()); }
            catch (SyncthingApiException ex) when (ex.StatusCode == 404) { return null; }
        }

        public void SaveFolder(JObject folder)
        {
            string id = (string)folder["id"];
            if (GetFolder(id) == null)
            {
                try
                {
                    SendAsync(HttpMethod.Post, "/rest/config/folders", folder.ToString()).GetAwaiter().GetResult();
                    return;
                }
                catch (SyncthingApiException ex) when (ex.StatusCode == 409 || ex.StatusCode == 422) { /* fall through to PUT */ }
            }
            SendAsync(HttpMethod.Put, "/rest/config/folders/" + Esc(id), folder.ToString()).GetAwaiter().GetResult();
        }

        /// <summary>Folder state; an empty object when the core cannot answer for this folder right now.</summary>
        public JObject GetFolderStatusSafe(string folderId) => TryGet("/rest/db/status?folder=" + Esc(folderId));

        public JObject GetFolderStatus(string folderId) =>
            JObject.Parse(SendAsync(HttpMethod.Get, "/rest/db/status?folder=" + Esc(folderId), null).GetAwaiter().GetResult());

        public JObject GetCompletion(string folderId, string deviceId)
        {
            string path = "/rest/db/completion?folder=" + Esc(folderId) + (deviceId != null ? "&device=" + Esc(deviceId) : "");
            return JObject.Parse(SendAsync(HttpMethod.Get, path, null).GetAwaiter().GetResult());
        }

        /// <summary>
        /// How much of the folder a member has; an empty object (reads as 0) when
        /// the core cannot tell, for example while the folder is paused.
        /// </summary>
        public JObject GetCompletionSafe(string folderId, string deviceId)
        {
            string path = "/rest/db/completion?folder=" + Esc(folderId) + (deviceId != null ? "&device=" + Esc(deviceId) : "");
            return TryGet(path);
        }

        private JObject TryGet(string path)
        {
            try
            {
                string text = SendAsync(HttpMethod.Get, path, null).GetAwaiter().GetResult();
                return JObject.Parse(text) as JObject ?? new JObject();
            }
            catch (SyncthingApiException)
            {
                return new JObject();
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return new JObject();
            }
        }

        public JObject GetFolderErrors(string folderId) =>
            JObject.Parse(SendAsync(HttpMethod.Get, "/rest/folder/errors?folder=" + Esc(folderId), null).GetAwaiter().GetResult());

        public void Scan(string folderId) =>
            SendAsync(HttpMethod.Post, "/rest/db/scan?folder=" + Esc(folderId), "").GetAwaiter().GetResult();

        // ---- ignores ------------------------------------------------------

        public string[] GetIgnores(string folderId)
        {
            JObject result = JObject.Parse(SendAsync(HttpMethod.Get, "/rest/db/ignores?folder=" + Esc(folderId), null).GetAwaiter().GetResult());
            JArray lines = result["ignore"] as JArray;
            if (lines == null) return new string[0];
            List<string> result2 = new List<string>();
            foreach (JToken line in lines) result2.Add((string)line);
            return result2.ToArray();
        }

        public void SetIgnores(string folderId, IEnumerable<string> lines)
        {
            JObject body = new JObject { ["ignore"] = new JArray(lines), ["expanded"] = new JArray() };
            SendAsync(HttpMethod.Post, "/rest/db/ignores?folder=" + Esc(folderId), body.ToString()).GetAwaiter().GetResult();
        }

        // ---- options / GUI ------------------------------------------------

        public JObject GetOptions() => JObject.Parse(SendAsync(HttpMethod.Get, "/rest/config/options", null).GetAwaiter().GetResult());

        public void PatchOptions(JObject patch) =>
            SendAsync(HttpMethod.Put, "/rest/config/options", patch.ToString()).GetAwaiter().GetResult();

        public JObject GetGui() => JObject.Parse(SendAsync(HttpMethod.Get, "/rest/config/gui", null).GetAwaiter().GetResult());

        // ---- runtime state ------------------------------------------------

        /// <summary>Map of device ID to connection info for the currently connected devices.</summary>
        public JObject GetConnections() =>
            (JObject)JObject.Parse(SendAsync(HttpMethod.Get, "/rest/system/connections", null).GetAwaiter().GetResult())["connections"] ?? new JObject();

        /// <summary>Devices that tried to connect but are not configured yet: ID to {time, name, address}.</summary>
        public JObject GetPendingDevices() =>
            JObject.Parse(SendAsync(HttpMethod.Get, "/rest/cluster/pending/devices", null).GetAwaiter().GetResult());
    }
}
