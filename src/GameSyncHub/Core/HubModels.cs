using System;
using System.Collections.Generic;

namespace GameSyncHub.Core
{
    /// <summary>Another member of the shared folder, as seen from this computer.</summary>
    public sealed class MemberState
    {
        public string DeviceId;
        public string Name;
        public int? Octet;
        /// <summary>Address this computer dials for the member (null when only discovery is available).</summary>
        public string PlannedAddress;
        public bool Connected;
        public bool Paused;
        /// <summary>Link the live connection uses; None when not connected.</summary>
        public LinkKind ViaLink;
        public string RemoteAddress;
        /// <summary>Percent of the shared folder this member has, as seen from here (100 when in sync).</summary>
        public double Completion;
        public long NeedBytes;
        public long NeedItems;
        public bool Introducer;

        public bool IsReachableOnLink;
        /// <summary>Every link the member answered on when probed (empty when only the live connection is known).</summary>
        public IReadOnlyList<LinkKind> Links = Array.Empty<LinkKind>();
    }

    public sealed class PendingRequest
    {
        public string DeviceId;
        public string Name;
        public string Address;
        public int? SuggestedOctet;
    }

    public sealed class ChangeRecord
    {
        public DateTime Time;
        public string Item;
        public string Action;      // update / delete / metadata
        public bool IsError;
        public string Error;
    }

    public sealed class Notice
    {
        /// <summary>"info", "warn" or "error".</summary>
        public string Kind;
        public string Message;
    }

    /// <summary>Another member announced that it wants to sync; this computer may accept or decline.</summary>
    public sealed class SyncOffer
    {
        public string Id;
        public string FromDeviceId;
        public string FromName;
        public DateTime Time;
        /// <summary>True when this is the first copy of the folder handed to a new member (accepted automatically).</summary>
        public bool IsInitial;
    }

    public sealed class OfferResponse
    {
        public string DeviceId;
        public string Name;
        public bool Connected;
        /// <summary>null: no answer yet; "accepted"; "declined"; "none": not part of this round.</summary>
        public string Result;
        /// <summary>Percent of the folder the member has (as seen from here).</summary>
        public double Completion;
    }

    /// <summary>The sync round this computer started with 数据同步.</summary>
    public sealed class OwnSyncOffer
    {
        public DateTime Time;
        public bool IsInitial;
        public IReadOnlyList<OfferResponse> Responses = Array.Empty<OfferResponse>();
    }

    /// <summary>Immutable view of everything the UI shows; replaced atomically on every poll.</summary>
    public sealed class HubSnapshot
    {
        public bool CoreRunning;
        public string CoreError;
        public string CoreVersion = SyncthingBuild.Version;
        public string OwnDeviceId;
        public string OwnName;
        public string OwnAddress;
        public bool HasSharedFolder;
        public string SharedFolderPath;
        public string FolderLabel;
        public bool IsInitiator;
        public bool IsWaitingForApproval;

        public string FolderState;       // idle / scanning / syncing / paused ...
        public long NeedBytes;
        public long NeedItems;
        public long GlobalBytes;
        public int GlobalFiles;

        /// <summary><see cref="AppConfig.ManualMode"/> or <see cref="AppConfig.AutoMode"/>.</summary>
        public string SyncMode = AppConfig.ManualMode;
        /// <summary>True while the shared folder exchanges files with the other members.</summary>
        public bool GateOpen;
        /// <summary>Members waiting for this computer's answer (接收 / 不接收).</summary>
        public IReadOnlyList<SyncOffer> Offers = Array.Empty<SyncOffer>();
        /// <summary>The round started here and still waiting for answers, or null.</summary>
        public OwnSyncOffer OwnOffer;
        /// <summary>Names of the members whose data is being received right now.</summary>
        public IReadOnlyList<string> ReceivingFrom = Array.Empty<string>();

        public IReadOnlyList<MemberState> Members = Array.Empty<MemberState>();
        public IReadOnlyList<PendingRequest> Pending = Array.Empty<PendingRequest>();
        public LinkSnapshot Links = LinkSnapshot.Empty;
        public NetworkInitResult NetworkInit;
        public int ConflictCount;
        public IReadOnlyList<string> ConflictSamples = Array.Empty<string>();
        public IReadOnlyList<ChangeRecord> RecentChanges = Array.Empty<ChangeRecord>();
        public DateTime UpdatedAt;

        public bool ManualSync => SyncMode != AppConfig.AutoMode;

        public bool IsBusy
        {
            get { return FolderState == "scanning" || FolderState == "sync-preparing" || FolderState == "syncing"; }
        }

        public int ConnectedCount
        {
            get
            {
                int count = 0;
                foreach (MemberState member in Members) if (member.Connected) count++;
                return count;
            }
        }
    }
}
