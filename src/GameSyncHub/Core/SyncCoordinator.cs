using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace GameSyncHub.Core
{
    /// <summary>An announcement this computer wrote into the control folder.</summary>
    internal sealed class OutgoingOffer
    {
        public string Id;
        public DateTime TimeUtc;
        public bool Initial;
        public HashSet<string> Targets = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>This computer accepted an offer and keeps its folder open until the data arrived.</summary>
    internal sealed class IncomingSession
    {
        public string DeviceId;
        public string OfferId;
        public DateTime StartedUtc;
        public DateTime LastProgressUtc;
        public long LastNeedBytes = -1;
    }

    /// <summary>
    /// Decides when the shared folder is allowed to exchange files.
    ///
    /// In "manual" mode the folder is paused in Syncthing except while this
    /// computer has something to do: after the user pressed 数据同步 (an
    /// "offer" is announced), or after accepting someone else's offer (a
    /// "session"), or while a brand-new member receives the first copy of
    /// the folder. Announcements and answers travel in a second, tiny folder
    /// ("control") that is never paused, so they use the same encrypted,
    /// approved connections as the data and need no extra port.
    ///
    /// In "auto" mode the folder is never paused; incoming offers are
    /// answered automatically so the sender learns that the data arrived.
    /// </summary>
    public sealed class SyncCoordinator
    {
        /// <summary>How long an unanswered offer stays open on the sender.</summary>
        public static readonly TimeSpan OfferLifetime = TimeSpan.FromHours(2);
        /// <summary>How long an accepted offer waits for data that does not come.</summary>
        public static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(20);
        /// <summary>A member that is offline this long is skipped instead of holding up the round.</summary>
        public static readonly TimeSpan OfflineGrace = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);

        private readonly HubController _hub;
        private readonly HubLog _log;
        private readonly object _state = new object();

        private OutgoingOffer _broadcast;     // started with the 数据同步 button: for every member
        private OutgoingOffer _initial;       // first copy of the folder for newly approved members
        private readonly Dictionary<string, SyncOffer> _incoming = new Dictionary<string, SyncOffer>(StringComparer.Ordinal);
        private readonly Dictionary<string, IncomingSession> _sessions = new Dictionary<string, IncomingSession>(StringComparer.Ordinal);
        private readonly HashSet<string> _announced = new HashSet<string>(StringComparer.Ordinal);
        private string _ownId;
        private DateTime _lastRoundLogUtc = DateTime.MinValue;

        public SyncCoordinator(HubController hub)
        {
            _hub = hub ?? throw new ArgumentNullException(nameof(hub));
            _log = hub.Log;
        }

        // ------------------------------------------------------------------
        // User actions
        // ------------------------------------------------------------------

        /// <summary>
        /// The 数据同步 button: announces this computer's changes to every
        /// member and waits for their answer. Pressing it again starts a new
        /// round (members who already answered are asked again).
        /// </summary>
        public string PressSync()
        {
            lock (_state)
            {
                SyncthingApi api = _hub.Api;
                string ownId = _ownId ?? _hub.OwnDeviceId;
                if (_hub.Config.FolderId == null) return "这台电脑还没有共享文件夹。";
                if (api == null || ownId == null) return "同步内核尚未启动，请稍等几秒钟再试。";
                List<MemberState> members = _hub.Snapshot.Members.ToList();
                if (members.Count == 0) return "还没有其他成员。先把邀请码发给其他电脑，等他们加入后再点「数据同步」。";
                try
                {
                    if (_broadcast != null) CloseOutgoing(api, _broadcast);
                    OutgoingOffer offer = new OutgoingOffer { Id = ControlChannel.NewOfferId(ownId), TimeUtc = DateTime.UtcNow };
                    WriteControlFile(api, ControlChannel.OfferFileName(offer.Id),
                        ControlChannel.SerializeOffer(offer.Id, ownId, _hub.Config.DeviceName, false, new string[0]));
                    _broadcast = offer;
                    api.Scan(ControlChannel.FolderIdFor(_hub.Config.FolderId));
                    _log.Info("已发起数据同步，等待其他成员回应。");
                    _hub.NudgeReconnect(force: true);
                    _hub.RaiseStateChanged();
                    return null;
                }
                catch (Exception ex)
                {
                    _log.Error("发起数据同步失败：" + ex.Message);
                    return "发起数据同步失败：" + ex.Message;
                }
            }
        }

        /// <summary>Ends this computer's outgoing announcement; members who did not answer are not asked again.</summary>
        public void EndSync()
        {
            lock (_state)
            {
                SyncthingApi api = _hub.Api;
                if (_broadcast == null || api == null) return;
                CloseOutgoing(api, _broadcast);
                _log.Info("已结束本次数据同步。");
                _hub.RaiseStateChanged();
            }
        }

        public string AcceptOffer(string offerId)
        {
            lock (_state)
            {
                SyncthingApi api = _hub.Api;
                SyncOffer offer;
                if (api == null || offerId == null || !_incoming.TryGetValue(offerId, out offer)) return "这个同步请求已经不在了。";
                try
                {
                    AcceptCore(api, offer.Id, offer.FromDeviceId, NameOf(offer.FromDeviceId) ?? offer.FromName, automatic: false);
                    _hub.RaiseStateChanged();
                    return null;
                }
                catch (Exception ex)
                {
                    _log.Error("接收数据失败：" + ex.Message);
                    return "接收数据失败：" + ex.Message;
                }
            }
        }

        public string DeclineOffer(string offerId)
        {
            lock (_state)
            {
                SyncthingApi api = _hub.Api;
                SyncOffer offer;
                if (api == null || offerId == null || !_incoming.TryGetValue(offerId, out offer)) return "这个同步请求已经不在了。";
                try
                {
                    _hub.Config.MarkOfferHandled(offer.Id);
                    _hub.SaveConfig();
                    _incoming.Remove(offerId);
                    WriteControlFile(api, ControlChannel.AckFileName(offer.Id, _ownId),
                        ControlChannel.SerializeAck(offer.Id, _ownId, _hub.Config.DeviceName, false));
                    api.Scan(ControlChannel.FolderIdFor(_hub.Config.FolderId));
                    _log.Info("未接收「" + (NameOf(offer.FromDeviceId) ?? offer.FromName) + "」的数据更新。");
                    _hub.RaiseStateChanged();
                    return null;
                }
                catch (Exception ex)
                {
                    _log.Error("发送拒绝结果失败：" + ex.Message);
                    return "操作没有完成：" + ex.Message;
                }
            }
        }

        /// <summary>Initiator side, after approving a new member: send that member the first copy of the folder.</summary>
        public void StartInitialDelivery(string deviceId)
        {
            lock (_state)
            {
                SyncthingApi api = _hub.Api;
                string ownId = _ownId ?? _hub.OwnDeviceId;
                if (api == null || ownId == null || string.IsNullOrEmpty(deviceId) || deviceId == ownId) return;
                try
                {
                    if (_initial == null) _initial = new OutgoingOffer { Id = ControlChannel.NewOfferId(ownId), TimeUtc = DateTime.UtcNow, Initial = true };
                    if (!_initial.Targets.Add(deviceId)) return;
                    WriteControlFile(api, ControlChannel.OfferFileName(_initial.Id),
                        ControlChannel.SerializeOffer(_initial.Id, ownId, _hub.Config.DeviceName, true, _initial.Targets.ToArray()));
                    api.Scan(ControlChannel.FolderIdFor(_hub.Config.FolderId));
                    _log.Info("新成员已获批准，开始向它发送共享文件夹的现有文件。");
                }
                catch (Exception ex)
                {
                    _log.Error("通知新成员接收文件失败：" + ex.Message);
                }
            }
        }

        public void ForgetDevice(string deviceId)
        {
            lock (_state)
            {
                _sessions.Remove(deviceId);
                foreach (string id in _incoming.Values.Where(o => o.FromDeviceId == deviceId).Select(o => o.Id).ToList()) _incoming.Remove(id);
            }
        }

        public void CoreStopped()
        {
            lock (_state)
            {
                // The announcement files stay in the control folder; the next start picks them up again.
                _broadcast = null;
                _initial = null;
                _sessions.Clear();
                _incoming.Clear();
            }
        }

        // ------------------------------------------------------------------
        // Poll
        // ------------------------------------------------------------------

        public void Tick(SyncthingApi api, HubSnapshot snapshot, List<MemberState> members, JObject folderConfig, string ownId)
        {
            lock (_state)
            {
                _ownId = ownId;
                Dictionary<string, ControlMessage> others, acks;
                List<ControlMessage> mine;
                ReadMessages(_hub.Paths.ControlDir, ownId, out others, out acks, out mine);
                DateTime now = DateTime.UtcNow;

                // Our own announcements survive a restart: recover them from their files.
                // A round this computer already finished is never recovered: its file may
                // still arrive back from a member that has not applied the deletion yet.
                foreach (ControlMessage file in mine)
                {
                    if (_hub.Config.IsHandledOffer(file.Id) || now - file.TimeUtc > OfferLifetime)
                    {
                        TryDelete(file.FileName);
                        continue;
                    }
                    if (file.Initial)
                    {
                        if (_initial == null) { _initial = FromFile(file); _log.Info("继续未完成的首次发送。"); }
                        else if (_initial.Id != file.Id)
                        {
                            if (file.TimeUtc > _initial.TimeUtc) _initial = FromFile(file); else TryDelete(file.FileName);
                        }
                    }
                    else
                    {
                        if (_broadcast == null) { _broadcast = FromFile(file); _log.Info("继续未完成的数据同步。"); }
                        else if (_broadcast.Id != file.Id)
                        {
                            if (file.TimeUtc > _broadcast.TimeUtc) _broadcast = FromFile(file); else TryDelete(file.FileName);
                        }
                    }
                }
                if (_broadcast != null && !mine.Any(m => !m.Initial && m.Id == _broadcast.Id)) _broadcast = null;
                if (_initial != null && !mine.Any(m => m.Initial && m.Id == _initial.Id)) _initial = null;

                // Offers from other members.
                foreach (ControlMessage offer in others.Values)
                {
                    if (_hub.Config.IsHandledOffer(offer.Id)) continue;
                    if (now - offer.TimeUtc > OfferLifetime)
                    {
                        _incoming.Remove(offer.Id);
                        AnswerCore(api, offer, false);
                        continue;
                    }
                    if (offer.Initial && !offer.Targets.Contains(ownId))
                    {
                        // The first copy is meant for someone else; nothing to answer.
                        _hub.Config.MarkOfferHandled(offer.Id);
                        _hub.SaveConfig();
                        continue;
                    }
                    if (_incoming.ContainsKey(offer.Id)) continue;
                    bool automatic = !_hub.Config.ManualSync || _sessions.ContainsKey(offer.From) || offer.Targets.Contains(ownId);
                    if (automatic) AcceptCore(api, offer.Id, offer.From, NameOf(members, offer) ?? offer.FromName, true);
                    else
                    {
                        _incoming[offer.Id] = new SyncOffer
                        {
                            Id = offer.Id,
                            FromDeviceId = offer.From,
                            FromName = NameOf(members, offer) ?? offer.FromName,
                            Time = offer.TimeUtc.ToLocalTime(),
                            IsInitial = offer.Initial,
                        };
                        if (_announced.Add(offer.Id))
                        {
                            _log.Info("「" + offer.FromName + "」发来了数据更新，等待本机选择接收或不接收。");
                            _hub.RaiseNotice("info", "「" + offer.FromName + "」发来了数据更新。打开主窗口选择「接收」或「不接收」。");
                        }
                    }
                }
                foreach (string gone in _incoming.Keys.Where(id => !others.ContainsKey(id)).ToList()) _incoming.Remove(gone);

                // Accepted offers: done when nothing is needed any more, stopped when nothing happens for a while.
                foreach (KeyValuePair<string, IncomingSession> pair in _sessions.ToList())
                {
                    MemberState member = members.FirstOrDefault(m => m.DeviceId == pair.Key);
                    IncomingSession session = pair.Value;
                    if (member != null && snapshot.NeedBytes != session.LastNeedBytes)
                    {
                        session.LastNeedBytes = snapshot.NeedBytes;
                        session.LastProgressUtc = now;
                    }
                    if (snapshot.IsBusy) session.LastProgressUtc = now;
                    bool settled = snapshot.FolderState == "idle" && snapshot.NeedBytes == 0 && snapshot.NeedItems == 0;
                    bool arrived = member != null && member.Connected && settled && member.Completion >= 100 && now - session.StartedUtc > SettleTime;
                    bool stalled = now - session.StartedUtc > SettleTime && now - session.LastProgressUtc > SessionTimeout;
                    if (!arrived && !stalled && member != null) continue;
                    _sessions.Remove(pair.Key);
                    string name = member?.Name ?? "对方";
                    if (arrived)
                    {
                        _log.Info("已接收「" + name + "」的数据更新。");
                        _hub.RaiseNotice("info", "已接收「" + name + "」的数据更新。");
                    }
                    else if (member == null)
                    {
                        _log.Info("发来数据的成员已被移除，停止接收。");
                    }
                    else
                    {
                        _log.Warn("等待「" + name + "」的数据超时，已停止接收。");
                        _hub.RaiseNotice("warn", "一直没有收到「" + name + "」的数据（对方不在线或连接断开），已停止等待。对方上线后可以再点一次「数据同步」。");
                    }
                }

                // Our own announcements: collect answers and close when everyone is served.
                OutgoingOffer shown = _broadcast ?? _initial;
                List<OfferResponse> responses = new List<OfferResponse>();
                foreach (MemberState member in members)
                {
                    OfferResponse row = new OfferResponse
                    {
                        DeviceId = member.DeviceId,
                        Name = member.Name,
                        Connected = member.Connected,
                        Completion = member.Completion,
                    };
                    if (shown != null && (!shown.Initial || shown.Targets.Contains(member.DeviceId)))
                    {
                        ControlMessage ack;
                        row.Result = acks.TryGetValue(shown.Id + "|" + member.DeviceId, out ack) ? ack.Result : null;
                    }
                    else
                    {
                        row.Result = "none";   // not part of this round
                    }
                    responses.Add(row);
                }
                if (shown != null)
                {
                    int accepted = 0, declined = 0, waiting = 0, skipped = 0;
                    bool complete = true;
                    // A round is over when every member that is online has answered, the accepting
                    // ones have our data and we need nothing ourselves. A member that is offline
                    // cannot be asked; after a short grace it is skipped instead of blocking everyone.
                    bool weAreDone = snapshot.NeedBytes == 0 && snapshot.NeedItems == 0 && !snapshot.IsBusy &&
                                     now - shown.TimeUtc > SettleTime;
                    bool offlineGraceOver = now - shown.TimeUtc > OfflineGrace;
                    foreach (OfferResponse row in responses)
                    {
                        if (row.Result == "none") continue;
                        if (row.Result == ControlChannel.Declined) { declined++; continue; }
                        MemberState member = members.First(m => m.DeviceId == row.DeviceId);
                        if (row.Result == ControlChannel.Accepted)
                        {
                            accepted++;
                            if (!row.Connected)
                            {
                                if (offlineGraceOver) skipped++;
                                else complete = false;
                            }
                            else if (member.NeedBytes != 0 || member.NeedItems != 0 || !weAreDone)
                            {
                                complete = false;
                            }
                            continue;
                        }
                        if (!row.Connected && offlineGraceOver)
                        {
                            skipped++;
                            continue;
                        }
                        waiting++;
                        complete = false;
                    }
                    bool expired = now - shown.TimeUtc > OfferLifetime;
                    bool stalled = now - shown.TimeUtc > TimeSpan.FromMinutes(10);
                    if (!complete && !expired && !stalled && now - _lastRoundLogUtc > TimeSpan.FromSeconds(20))
                    {
                        // Kept short but concrete: this is the line to read when a round does not end.
                        _lastRoundLogUtc = now;
                        List<string> parts = new List<string>();
                        foreach (OfferResponse row in responses.Where(r => r.Result != "none"))
                        {
                            MemberState member = members.First(m => m.DeviceId == row.DeviceId);
                            parts.Add(row.Name + ": " + (row.Result ?? "waiting") + ", connected=" + row.Connected +
                                      ", completion=" + member.Completion.ToString("0.#") + ", need=" + member.NeedBytes);
                        }
                        _log.Info("同步进行中（本机待接收 " + snapshot.NeedBytes + "）：" + string.Join("；", parts));
                    }
                    if (complete || expired || stalled)
                    {
                        string summary;
                        if (complete)
                        {
                            summary = accepted == 0
                                ? "其他成员都没有接收这次数据更新。"
                                : "数据同步完成：" + accepted + " 台已接收" + (declined > 0 ? "，" + declined + " 台未接收" : "") +
                                  (skipped > 0 ? "，" + skipped + " 台没联网已跳过" : "") + "。";
                        }
                        else if (stalled && accepted > 0)
                        {
                            summary = "数据同步已结束：" + accepted + " 台已接收，其余电脑没有在 10 分钟内回应。对方上线后可以再点一次「数据同步」。";
                        }
                        else
                        {
                            summary = waiting > 0
                                ? "没有等到 " + waiting + " 台电脑的回应，本次数据同步已结束。对方上线后可以再点一次「数据同步」。"
                                : "本次数据同步已结束。";
                        }
                        _log.Info(summary);
                        CloseOutgoing(api, shown);
                        _hub.RaiseNotice(complete ? "info" : "warn", summary);
                    }
                }

                // Answers whose offer is gone (and not on its way any more) are deleted; the deletion syncs to everyone.
                foreach (ControlMessage ack in acks.Values)
                {
                    if (others.ContainsKey(ack.Offer) || mine.Any(m => m.Id == ack.Offer)) continue;
                    if (now - ack.TimeUtc <= _hub.Settings.AckGrace) continue;
                    TryDelete(ack.FileName);
                    _log.Info("清理已结束同步的通知文件。");
                }

                // Any announcement of ours that is not the round in progress is stale. This also
                // catches files a member sends back before it has applied our deletion.
                SweepStaleOwnAnnouncements(api);

                // The gate: paused unless there is a reason to exchange files.
                bool open = !_hub.Config.ManualSync || _broadcast != null || _initial != null || _sessions.Count > 0;
                if (folderConfig != null && ((bool?)folderConfig["paused"] == true) == open)
                {
                    folderConfig["paused"] = !open;
                    api.SaveFolder(folderConfig);
                    _log.Info(open ? "共享文件夹开始交换文件。" : "共享文件夹已暂停（手动同步：改动留在本机，直到点「数据同步」）。");
                    if (open) _hub.ScanSharedFolderInBackground();
                }

                snapshot.SyncMode = _hub.Config.SyncMode;
                snapshot.GateOpen = open;
                snapshot.Offers = _incoming.Values.OrderBy(o => o.Time).ToList();
                snapshot.OwnOffer = shown == null ? null : new OwnSyncOffer
                {
                    Time = shown.TimeUtc.ToLocalTime(),
                    IsInitial = shown.Initial,
                    Responses = responses.Where(r => r.Result != "none").ToList(),
                };
                snapshot.ReceivingFrom = _sessions.Keys
                    .Select(id => members.FirstOrDefault(m => m.DeviceId == id)?.Name)
                    .Where(name => name != null)
                    .ToList();
            }
        }

        // ------------------------------------------------------------------
        // Internals
        // ------------------------------------------------------------------

        private static OutgoingOffer FromFile(ControlMessage file) => new OutgoingOffer
        {
            Id = file.Id,
            TimeUtc = file.TimeUtc,
            Initial = file.Initial,
            Targets = new HashSet<string>(file.Targets ?? new string[0], StringComparer.Ordinal),
        };

        /// <summary>
        /// Deletes every announcement that this computer wrote but is no longer running.
        /// Own announcements carry our short device id in the file name, so this needs no
        /// parsing and works even while a file is being replaced by the sync process.
        /// </summary>
        private void SweepStaleOwnAnnouncements(SyncthingApi api)
        {
            string ownId = _ownId;
            if (string.IsNullOrEmpty(ownId)) return;
            string suffix = "-" + ControlChannel.ShortId(ownId) + ".json";
            string activeId = _broadcast != null ? _broadcast.Id : _initial != null ? _initial.Id : null;
            string activeName = activeId != null ? ControlChannel.OfferFileName(activeId) : null;
            string[] files;
            try { files = System.IO.Directory.GetFiles(_hub.Paths.ControlDir, "offer-*.json"); }
            catch (Exception) { return; }
            bool deleted = false;
            foreach (string path in files)
            {
                string name = System.IO.Path.GetFileName(path);
                if (name == activeName || !name.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (TryDelete(name)) deleted = true;
                _log.Info("清理已结束的同步通知。");
            }
            if (deleted)
            {
                string controlId = ControlFolderIdOfHub();
                if (controlId == null) return;
                try { api.Scan(controlId); }
                catch (Exception ex) { _log.Warn("重新扫描通知文件夹失败：" + ex.Message); }
            }
        }

        private string ControlFolderIdOfHub() => _hub.Config.FolderId != null ? ControlChannel.FolderIdFor(_hub.Config.FolderId) : null;

        private static string NameOf(List<MemberState> members, ControlMessage offer) =>
            members.FirstOrDefault(m => m.DeviceId == offer.From)?.Name;

        private string NameOf(string deviceId) => _hub.Snapshot.Members.FirstOrDefault(m => m.DeviceId == deviceId)?.Name;

        private void AcceptCore(SyncthingApi api, string offerId, string from, string fromName, bool automatic)
        {
            _hub.Config.MarkOfferHandled(offerId);
            _hub.SaveConfig();
            _incoming.Remove(offerId);
            WriteControlFile(api, ControlChannel.AckFileName(offerId, _ownId),
                ControlChannel.SerializeAck(offerId, _ownId, _hub.Config.DeviceName, true));
            api.Scan(ControlChannel.FolderIdFor(_hub.Config.FolderId));
            if (_hub.Config.ManualSync)
            {
                DateTime now = DateTime.UtcNow;
                _sessions[from] = new IncomingSession { DeviceId = from, OfferId = offerId, StartedUtc = now, LastProgressUtc = now };
            }
            _log.Info((automatic ? "自动接收" : "接收") + "「" + (fromName ?? "对方") + "」的数据更新。");
            if (!automatic) _hub.RaiseNotice("info", "正在接收「" + (fromName ?? "对方") + "」的数据更新。");
        }

        private void AnswerCore(SyncthingApi api, ControlMessage offer, bool accepted)
        {
            try
            {
                _hub.Config.MarkOfferHandled(offer.Id);
                _hub.SaveConfig();
                WriteControlFile(api, ControlChannel.AckFileName(offer.Id, _ownId), ControlChannel.SerializeAck(offer.Id, _ownId, _hub.Config.DeviceName, accepted));
                api.Scan(ControlChannel.FolderIdFor(_hub.Config.FolderId));
                _log.Info("「" + offer.FromName + "」的同步请求已过期，已自动拒绝。");
            }
            catch (Exception ex)
            {
                _log.Warn("处理过期的同步请求失败：" + ex.Message);
            }
        }

        private void CloseOutgoing(SyncthingApi api, OutgoingOffer offer)
        {
            if (ReferenceEquals(offer, _broadcast)) _broadcast = null;
            if (ReferenceEquals(offer, _initial)) _initial = null;
            // Remember the id: the file may still come back from a member that has not
            // applied the deletion yet, and it must not reopen the round.
            _hub.Config.MarkOfferHandled(offer.Id);
            _hub.SaveConfig();
            TryDelete(ControlChannel.OfferFileName(offer.Id));
        }

        /// <summary>Control-folder files are only ever read from one fixed directory by plain file name.</summary>
        private static void ReadMessages(string directory, string ownId,
            out Dictionary<string, ControlMessage> offersFromOthers, out Dictionary<string, ControlMessage> acks, out List<ControlMessage> ownOffers)
        {
            offersFromOthers = new Dictionary<string, ControlMessage>(StringComparer.Ordinal);
            acks = new Dictionary<string, ControlMessage>(StringComparer.Ordinal);
            ownOffers = new List<ControlMessage>();
            string[] files;
            try { files = Directory.GetFiles(directory, "*.json"); }
            catch (Exception)
            {
                return;   // no control folder yet (or not readable this moment); nothing to do
            }
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                if (!name.StartsWith(ControlChannel.OfferPrefix, StringComparison.Ordinal) &&
                    !name.StartsWith(ControlChannel.AckPrefix, StringComparison.Ordinal)) continue;
                ControlMessage message;
                try { message = ControlChannel.Parse(name, File.ReadAllText(file)); }
                catch (IOException) { continue; }            // being written or replaced; next poll
                catch (UnauthorizedAccessException) { continue; }
                if (message == null) continue;
                if (message.Type == "ack")
                {
                    acks[message.Offer + "|" + message.From] = message;
                    continue;
                }
                if (message.From == ownId) ownOffers.Add(message);
                else offersFromOthers[message.Id] = message;
            }
        }

        private void WriteControlFile(SyncthingApi api, string fileName, string content)
        {
            if (string.IsNullOrEmpty(fileName) || Path.GetFileName(fileName) != fileName || !fileName.EndsWith(".json", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected control file name.");
            string target = Path.Combine(_hub.Paths.ControlDir, fileName);
            string tempDir = _hub.Paths.ControlTempDir;
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(_hub.Paths.ControlDir);
            string temp = Path.Combine(tempDir, fileName);
            File.WriteAllText(temp, content, new System.Text.UTF8Encoding(false));
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }

        /// <summary>Deletes one file from the control folder. Returns true when it is gone afterwards.</summary>
        private bool TryDelete(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || System.IO.Path.GetFileName(fileName) != fileName || !fileName.EndsWith(".json", StringComparison.Ordinal)) return false;
            try
            {
                string path = System.IO.Path.Combine(_hub.Paths.ControlDir, fileName);
                if (!System.IO.File.Exists(path)) return true;
                System.IO.File.Delete(path);
                return true;
            }
            catch (IOException ex)
            {
                _log.Warn("暂时无法删除通知文件 " + fileName + "：" + ex.Message);
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                _log.Warn("无法删除通知文件 " + fileName + "：" + ex.Message);
                return false;
            }
        }
    }
}
