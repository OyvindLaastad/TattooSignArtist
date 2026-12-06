using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Threading;
using System.IO.Compression;
using Stopwatch = System.Diagnostics.Stopwatch;
using UnityEngine;
using Oxide.Game.Rust.Cui;
using System.Globalization;
using UnityEngine.Networking;

namespace Oxide.Plugins
{
    [Info("TattooSignArtist", "Snus", "0.8.0")]
    [Description("Native Rust tattoo importer with indexed visual placement, incremental CUI, worker PNG encoding and undo/redo.")]
    public class TattooSignArtist : RustPlugin
    {
        private const string Perm = "tattoosignartist.use";
        private const string AdminPerm = "tattoosignartist.admin";
        private const ulong HeadPart = 64UL, BodyPart = 65UL;
        private static readonly byte[] Empty = new byte[0];
        private static readonly uint[] CrcTable = BuildCrcTable();
        private readonly Dictionary<ulong, Job> jobs = new Dictionary<ulong, Job>();
        private readonly Dictionary<ulong, float> cooldown = new Dictionary<ulong, float>();
        private readonly HashSet<string> allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Settings settings;
        private bool stopping;

        private sealed class Job
        {
            public Coroutine Routine;
            public UnityWebRequest Request;
            public BoundedDownload Handler;
            public volatile bool Cancelled;
            public string ResizeMode;
            public Color32 Background;
            public Editor Editor;
            public bool Admin;
            public BasePlayer Actor;
            public uint BaseHead, BaseBody;
        }

        private sealed class BoundedDownload : DownloadHandlerScript
        {
            private readonly MemoryStream buffer;
            private readonly int limit;
            public bool TooLarge { get; private set; }

            public BoundedDownload(int max) : base(new byte[32768])
            {
                limit = max;
                buffer = new MemoryStream(Math.Min(max, 65536));
            }

            protected override bool ReceiveData(byte[] data, int length)
            {
                if (length == 0) return true;
                if (data == null || length < 0 || length > data.Length) return false;
                if (length > limit - buffer.Length) { TooLarge = true; return false; }
                int needed = (int)buffer.Length + length;
                if (needed > buffer.Capacity)
                    buffer.Capacity = Math.Min(limit, Math.Max(needed, buffer.Capacity * 2));
                buffer.Write(data, 0, length);
                return true;
            }

            public byte[] ReadBytes() { return buffer.ToArray(); }
            public void ReleaseBuffer() { buffer.Dispose(); }
        }

        private class Settings
        {
            // False: Rust admins have a personal-use exemption. True: everyone needs use permission.
            public bool RequirePermissionForAdmins = false;
            public int MaxDownloadBytes = 12582912;
            public int MaxImageDimension = 4096;
            public int TimeoutSeconds = 25;
            public int CooldownSeconds = 10;
            public int MaxConcurrentImports = 2;
            public bool RequireNativeDimensions = false; // Legacy; output is always native size.
            public bool AllowAllHttpsHosts = true;
            public int MaxRedirects = 5;
            public bool AutoResizeImages = true;
            public bool PreserveAspectRatio = true;
            public bool PadTransparentBackground = true;
            public bool AllowJpegInput = true;
            // Null values migrate older configuration without changing existing preferences.
            public string ResizeMode = null;
            public string BackgroundColor = null;
            public int MaxSourcePixels = 16777216;
            public string PerformanceProfile = "balanced";
            // Zero uses the selected profile. Existing download limits are preserved.
            public int PreviewDebounceMs = 0;
            public int MaxRenderWorkers = 0;
            public int ModelCacheMiB = 0;
            public int UndoHistory = 0;
            public bool EnableDragPlacement = true;
            public int MaxOpenEditors = 8;
            public int EditorIdleMinutes = 20;
            public int MaxDraftLayers = 4;
            public int MaxEditorSourceMiB = 24;
            public int MaxModerationBackups = 5;
            public bool ConfirmModerationActions = true;
            // Opt-in until native sessions have been verified on the running Rust build.
            public bool EnableNative3D = false;
            public Dictionary<string, Region> Regions = new Dictionary<string, Region>();
            public List<string> AllowedHosts = new List<string> { "i.imgur.com", "cdn.discordapp.com", "media.discordapp.net", "raw.githubusercontent.com" };
        }

        protected override void LoadDefaultConfig() { Config.WriteObject(new Settings(), true); }

        private void Init()
        {
            bool valid = true;
            try { settings = Config.ReadObject<Settings>() ?? new Settings(); }
            catch (Exception ex)
            {
                valid = false;
                settings = new Settings { RequirePermissionForAdmins = true };
                PrintError("Invalid config: " + ex.Message);
            }

            settings.MaxDownloadBytes = Math.Max(1024, Math.Min(settings.MaxDownloadBytes, 16777216));
            settings.MaxImageDimension = Math.Max(64, Math.Min(settings.MaxImageDimension, 8192));
            settings.TimeoutSeconds = Math.Max(5, Math.Min(settings.TimeoutSeconds, 60));
            settings.CooldownSeconds = Math.Max(1, Math.Min(settings.CooldownSeconds, 3600));
            settings.MaxConcurrentImports = Math.Max(1, Math.Min(settings.MaxConcurrentImports, 4));
            settings.MaxRedirects = Math.Max(0, Math.Min(settings.MaxRedirects, 10));
            settings.MaxSourcePixels = Math.Max(262144, Math.Min(settings.MaxSourcePixels, 16777216));
            string mode;
            if (!TryMode(settings.ResizeMode, out mode))
                mode = settings.PreserveAspectRatio ? "fit" : "stretch";
            settings.ResizeMode = mode;
            Color32 background;
            if (!TryBackground(settings.BackgroundColor, out background))
                settings.BackgroundColor = settings.PadTransparentBackground ? "transparent" : "#000000";

            if (settings.AllowedHosts != null)
                foreach (string host in settings.AllowedHosts)
                    if (!string.IsNullOrWhiteSpace(host)) allowedHosts.Add(host.Trim());

            settings.MaxOpenEditors = Math.Max(1,Math.Min(20,settings.MaxOpenEditors));
            settings.EditorIdleMinutes = Math.Max(5,Math.Min(60,settings.EditorIdleMinutes));
            settings.MaxDraftLayers = Math.Max(1,Math.Min(6,settings.MaxDraftLayers));
            settings.MaxEditorSourceMiB = Math.Max(16,Math.Min(64,settings.MaxEditorSourceMiB));
            settings.MaxModerationBackups = Math.Max(1,Math.Min(20,settings.MaxModerationBackups));
            ConfigurePerformance();
            permission.RegisterPermission(Perm, this);
            permission.RegisterPermission(AdminPerm, this);
            InitModeration();
            if (valid) Config.WriteObject(settings, true);
            timer.Every(60f, PruneCooldown);
            timer.Every(30f, PruneEditors);
            timer.Every(1f, PollNativeSessions);
            timer.Every(.25f, PollQueuedApplies);
        }


        // Moderation: server console or explicit delegated permission. Native player tattoos
        // are modified only through ApplyTattoo, never by directly changing CRC fields.
        private const string ModRoot="TSA.Moderation";
        private readonly HashSet<ulong> importBans=new HashSet<ulong>();
        private readonly Dictionary<ulong,ModerationUi> moderationUi=new Dictionary<ulong,ModerationUi>();
        private string modFolder;
        private bool modReady;
        private Action<string> consoleModerationReply;
        private sealed class ModerationUi
        {
            public BasePlayer Player;
            public ulong Owner, Target;
            public int Page;
            public float Last;
            public string Token=Guid.NewGuid().ToString("N"), Head="", Body="", Mode="fit", Search="", Filter="all";
            public string[] Pending;
            public ulong PendingTarget;
            public uint PendingHead,PendingBody;
            public float PendingUntil;
        }
        private static bool SteamId(string value,out ulong id)
        {
            return ulong.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out id)
                && id>=76561197960265728UL && id<=76561202255233023UL;
        }
        private void InitModeration()
        {
            modFolder=Path.Combine(Oxide.Core.Interface.Oxide.DataDirectory,"TattooSignArtist","moderation");
            try
            {
                Directory.CreateDirectory(modFolder);
                string path=Path.Combine(modFolder,"bans.txt");
                if(File.Exists(path))foreach(string line in File.ReadAllLines(path))
                {
                    if(string.IsNullOrWhiteSpace(line))continue;
                    ulong id;
                    if(!SteamId(line.Trim(),out id))throw new InvalidDataException("Invalid ban record.");
                    importBans.Add(id);
                }
                modReady=true;
            }
            catch(Exception ex){modReady=false;PrintError("Moderation storage unavailable; imports disabled: "+ex.Message);}
        }
        private bool ImportBanned(ulong id){return !modReady||importBans.Contains(id);}
        private bool CanModerate(BasePlayer actor)
        {
            return !stopping && modReady && (ReferenceEquals(actor,null) ||
                (actor!=null && actor.IsConnected && permission.UserHasPermission(actor.UserIDString,AdminPerm)));
        }
        private void AdminReply(BasePlayer actor,string message)
        {
            if(ReferenceEquals(actor,null)){if(consoleModerationReply!=null)consoleModerationReply(message);else Puts(message);return;}
            if(actor!=null&&actor.IsConnected)SendReply(actor,message);
        }
        private static string ActorId(BasePlayer actor)
        {return ReferenceEquals(actor,null)?"server-console":actor!=null?actor.UserIDString:"disconnected";}
        private bool TargetReady(BasePlayer p)
        {return p!=null&&p.net!=null&&FileStorage.server!=null&&!p.IsDead()&&!p.HasTattooArtist()&&!NativeBusy(p.userID);}

        // Native character editor integration. The target owns the session and
        // Rust renders the actual character on the artist's client. Custom PNG
        // previews remain in the placement editor: never replace base textures
        // while Rust has pending native paint data.
        private sealed class NativeSession
        {
            public BasePlayer Actor, Target;
            public ulong ActorId, TargetId;
            public uint Head, Body;
            public bool Remote, CloseRequested;
        }
        private readonly Dictionary<ulong, NativeSession> nativeSessions = new Dictionary<ulong, NativeSession>();

        private bool NativeBusy(ulong id)
        {
            foreach(var session in nativeSessions.Values)
                if(session.ActorId==id||session.TargetId==id)return true;
            return false;
        }

        private bool NativeActive(NativeSession session)
        {
            return session.Target!=null&&session.Actor!=null
                && session.Target.TattooArtist==session.Actor;
        }

        private bool PersonalPermission(BasePlayer p)
        {
            return p!=null&&p.IsConnected&&!ImportBanned(p.userID)
                && (permission.UserHasPermission(p.UserIDString, Perm)
                    || (p.IsAdmin&&!settings.RequirePermissionForAdmins));
        }

        private void StartNativeEditor(BasePlayer actor,BasePlayer target,bool remote,Editor source=null)
        {
            if(actor==null||!actor.IsConnected||stopping)return;
            if(!settings.EnableNative3D){SendReply(actor,"Experimental Native 3D mode is disabled in the server configuration.");return;}
            if(remote?!CanModerate(actor):!PersonalPermission(actor))return;
            if(!remote&&target!=actor)return;
            if(!TargetReady(target)||actor.IsDead()||actor.IsWounded()||actor.HasTattooArtist()||NativeBusy(actor.userID))
            {SendReply(actor,"Native 3D unavailable: both players must be alive and outside other tattoo sessions.");return;}
            if(remote&&Vector3.Distance(actor.transform.position,target.transform.position)>2.5f)
            {SendReply(actor,"Stand within 2.5 metres of the target before opening Native 3D.");return;}
            if(RemoteLocked(target.userID,source)||RemoteLocked(actor.userID,source))
            {SendReply(actor,"Another moderator is editing one of these players.");return;}
            if(jobs.ContainsKey(actor.userID)||jobs.ContainsKey(target.userID))
            {SendReply(actor,"Finish or cancel the active plugin import first.");return;}
            foreach(var job in jobs.Values)
                if(job.Admin&&job.Actor==actor){SendReply(actor,"Finish the active moderation import first.");return;}
            // An artist can also be in a native session opened outside this plugin.
            foreach(var player in ModerationPlayers())
                if(player.TattooArtist==actor){SendReply(actor,"Close the existing native tattoo session first.");return;}
            Editor open;
            if(editors.TryGetValue(actor.userID,out open))
            {
                if((open.Remote&&open.Target!=target)||open.Busy||open.HasStage||open.RenderJob!=null
                    ||open.PendingRender||open.PreviewTimer!=null||HasUnsaved(open))
                {SendReply(actor,"Apply or close the pending placement editor first. Native 3D starts a separate session.");return;}
            }
            if(target!=actor&&editors.ContainsKey(target.userID))
            {SendReply(actor,"The target has an open plugin editor. Ask them to close it, or use admin cancel first.");return;}

            var session=new NativeSession{Actor=actor,Target=target,ActorId=actor.userID,TargetId=target.userID,
                Head=target.tattooHeadCrc,Body=target.tattooBodyCrc,Remote=remote};
            try
            {
                if(remote)
                {
                    byte[] oldHead=Existing(target,0),oldBody=Existing(target,1);
                    if(!ValidAdminTexture(oldHead,0)||!ValidAdminTexture(oldBody,1))
                        throw new InvalidDataException("Existing tattoo cannot be backed up safely.");
                    Audit(actor,session.TargetId,"native-3d","requested old="+session.Head+"/"+session.Body);
                    SaveBackup(session.TargetId,oldHead,oldBody);
                }
                CloseEditor(actor);CloseModeration(actor);
                // Register before starting, so nested hooks cannot open a second
                // plugin session. No auth-level elevation or arbitrary RPCs.
                nativeSessions[session.ActorId]=session;
                if(!target.StartTattooSession(actor))
                {
                    nativeSessions.Remove(session.ActorId);
                    if(remote)AuditResult(actor,session.TargetId,"native-3d","start-rejected");
                    SendReply(actor,"Rust rejected the native tattoo session. Reopen /tsil gui or the moderation editor.");
                    return;
                }
                if(remote)
                {
                    AuditResult(actor,session.TargetId,"native-3d","started");
                    if(target.IsConnected&&target!=actor)SendReply(target,"A server moderator opened your native tattoo editor.");
                }
                SendReply(actor,"Native 3D opened. Use Rust's native tools. Finish or discard there before reopening TattooSignArtist. Plugin placement history is not transferred.");
            }
            catch(Exception ex)
            {
                if(!NativeActive(session))nativeSessions.Remove(session.ActorId);
                if(remote)AuditResult(actor,session.TargetId,"native-3d","start-error");
                SendReply(actor,"Native 3D could not start: "+ex.GetBaseException().Message);
            }
        }

        private void RequestNativeClose(NativeSession session)
        {
            if(session.CloseRequested||!NativeActive(session))return;
            session.CloseRequested=true;
            try { session.Target.RequestEndTattooSession(); }
            catch(Exception ex){PrintWarning("Native tattoo close request failed: "+ex.GetBaseException().Message);}
        }

        private void PollNativeSessions()
        {
            foreach(var session in new List<NativeSession>(nativeSessions.Values))
            {
                if(!NativeActive(session))
                {
                    nativeSessions.Remove(session.ActorId);
                    if(session.Remote)
                    {
                        string detail=session.Target==null?"ended target-unavailable":
                            "ended crc="+session.Target.tattooHeadCrc+"/"+session.Target.tattooBodyCrc;
                        AuditResult(session.Actor,session.TargetId,"native-3d",detail);
                        if(session.Target!=null&&session.Target.IsConnected&&session.Target!=session.Actor
                            &&(session.Head!=session.Target.tattooHeadCrc||session.Body!=session.Target.tattooBodyCrc))
                            SendReply(session.Target,"Your tattoos were modified by a server moderator.");
                    }
                    if(session.Actor!=null&&session.Actor.IsConnected)
                        SendReply(session.Actor,"Native session ended. Reopen /tsil gui or /tsil admin edit <player> for custom image placement.");
                    continue;
                }
                bool permitted=session.Remote?CanModerate(session.Actor):PersonalPermission(session.Actor);
                if(!permitted||!settings.EnableNative3D)RequestNativeClose(session);
            }
        }

        private void NativeStatus(BasePlayer actor)
        {
            NativeSession session;
            if(!nativeSessions.TryGetValue(actor.userID,out session))
            {SendReply(actor,"No TattooSignArtist native session. Native 3D is "+(settings.EnableNative3D?"enabled":"disabled")+".");return;}
            SendReply(actor,"Native 3D target: "+session.TargetId+". Finish or discard inside Rust's native editor. Custom PNG placement is separate.");
        }

        private bool ImportAllowed(BasePlayer p,Job job)
        {
            if(job.Editor!=null)return EditorAllowed(p,job.Editor);
            if(!job.Admin)return Allowed(p);
            bool ok=CanModerate(job.Actor)&&TargetReady(p)&&p.tattooHeadCrc==job.BaseHead&&p.tattooBodyCrc==job.BaseBody;
            if(!ok)job.Cancelled=true;
            return ok;
        }
        private void ImportReply(BasePlayer p,Job job,string message)
        {if(job.Admin)AdminReply(job.Actor,message);else if(p!=null)SendReply(p,message);}
        private List<BasePlayer> ModerationPlayers()
        {
            var result=new List<BasePlayer>();
            var seen=new HashSet<ulong>();
            foreach(var p in BasePlayer.activePlayerList)
                if(p!=null&&seen.Add(p.userID))result.Add(p);
            foreach(var p in BasePlayer.sleepingPlayerList)
                if(p!=null&&seen.Add(p.userID))result.Add(p);
            result.Sort((a,b)=>{int c=StringComparer.OrdinalIgnoreCase.Compare(a.displayName,b.displayName);return c!=0?c:((ulong)a.userID).CompareTo((ulong)b.userID);});
            return result;
        }
        private BasePlayer ResolveModerationPlayer(string input,out string error)
        {
            error=null;
            if(string.IsNullOrWhiteSpace(input)){error="Specify a SteamID64 or player name.";return null;}
            ulong id;
            var players=ModerationPlayers();
            if(SteamId(input,out id))
            {
                foreach(var p in players)if(p.userID==id)return p;
                error="No online or sleeping player with that SteamID64.";return null;
            }
            var exact=new List<BasePlayer>();var partial=new List<BasePlayer>();
            foreach(var p in players)
            {
                string name=p.displayName??"";
                if(name.Equals(input,StringComparison.OrdinalIgnoreCase))exact.Add(p);
                else if(name.IndexOf(input,StringComparison.OrdinalIgnoreCase)>=0)partial.Add(p);
            }
            var matches=exact.Count>0?exact:partial;
            if(matches.Count==1)return matches[0];
            error=matches.Count==0?"Player not found.":"Ambiguous name; use SteamID64.";
            return null;
        }
        private string BackupPath(ulong id){return Path.Combine(modFolder,id.ToString(CultureInfo.InvariantCulture)+".backup");}
        private static void AtomicWrite(string path,Action<Stream> write)
        {
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var file=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {write(file);file.Flush(true);}
                if(File.Exists(path))File.Replace(tmp,path,null);
                else File.Move(tmp,path);
            }
            finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
        private string HistoryFolder(ulong id)
        {return Path.Combine(modFolder,"history",id.ToString(CultureInfo.InvariantCulture));}
        private string[] HistoryFiles(ulong id)
        {
            string folder=HistoryFolder(id);if(!Directory.Exists(folder))return new string[0];
            var files=Directory.GetFiles(folder,"*.backup");Array.Sort(files,StringComparer.Ordinal);Array.Reverse(files);return files;
        }
        private void ArchiveBackup(ulong id)
        {
            string old=BackupPath(id);if(!File.Exists(old))return;
            try
            {
                string folder=HistoryFolder(id);Directory.CreateDirectory(folder);
                string name=DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff",CultureInfo.InvariantCulture)+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".backup";
                File.Copy(old,Path.Combine(folder,name),false);
                var files=HistoryFiles(id);for(int i=settings.MaxModerationBackups;i<files.Length;i++)File.Delete(files[i]);
            }
            catch(Exception ex){PrintWarning("Moderation backup archive failed: "+ex.GetBaseException().Message);}
        }
        private void SaveBackup(ulong id,byte[] head,byte[] body)
        {
            ArchiveBackup(id);
            AtomicWrite(BackupPath(id),stream=>{
                using(var writer=new BinaryWriter(stream,System.Text.Encoding.UTF8,true))
                {writer.Write(0x54534142);writer.Write(1);writer.Write(head.Length);writer.Write(body.Length);writer.Write(head);writer.Write(body);}
            });
        }
        private void LoadBackup(ulong id,out byte[] head,out byte[] body)
        {ReadBackupFile(BackupPath(id),out head,out body);}
        private string ArchivedBackupPath(ulong id,string name)
        {
            if(string.IsNullOrEmpty(name)||name.Length>40)throw new InvalidDataException("Invalid backup ID.");
            foreach(char c in name)if(!char.IsLetterOrDigit(c)&&c!='-')throw new InvalidDataException("Invalid backup ID.");
            string path=Path.Combine(HistoryFolder(id),name+".backup");
            if(!File.Exists(path))throw new FileNotFoundException("Backup ID not found.");
            return path;
        }
        private void ReadBackupFile(string path,out byte[] head,out byte[] body)
        {
            using(var stream=File.OpenRead(path))
            using(var reader=new BinaryReader(stream))
            {
                if(reader.ReadInt32()!=0x54534142||reader.ReadInt32()!=1)throw new InvalidDataException("Unknown backup format.");
                int h=reader.ReadInt32(),b=reader.ReadInt32();
                if(h<0||h>NativeLimit(0)||b<0||b>NativeLimit(1)||stream.Length-stream.Position!=(long)h+b)
                    throw new InvalidDataException("Invalid backup length.");
                head=reader.ReadBytes(h);body=reader.ReadBytes(b);
            }
        }
        private void Audit(BasePlayer actor,ulong id,string action,string detail)
        {
            // No URLs or player-controlled names in the audit log.
            File.AppendAllText(Path.Combine(modFolder,"audit.log"),DateTime.UtcNow.ToString("o",CultureInfo.InvariantCulture)
                +" actor="+ActorId(actor)+" target="+id+" action="+action+" "+detail+Environment.NewLine);
        }
        private void AuditResult(BasePlayer actor,ulong id,string action,string detail)
        {
            try{Audit(actor,id,action,detail);}catch(Exception ex){PrintWarning("Moderation audit write failed: "+ex.Message);}
        }
        private void CancelTargetWork(BasePlayer target)
        {
            if(target==null)return;
            CloseTargetEditors(target);
            Job job;if(jobs.TryGetValue(target.userID,out job))Cancel(job);
        }
        private void SetImportBan(BasePlayer actor,ulong id,bool ban)
        {
            if(!CanModerate(actor))return;
            bool was=importBans.Contains(id);
            if(was==ban){AdminReply(actor,ban?"Already import-banned.":"Not import-banned.");return;}
            try
            {
                var next=new HashSet<ulong>(importBans);
                if(ban)next.Add(id);else next.Remove(id);
                Audit(actor,id,ban?"ban":"unban","requested");
                AtomicWrite(Path.Combine(modFolder,"bans.txt"),stream=>{
                    using(var writer=new StreamWriter(stream,new System.Text.UTF8Encoding(false),1024,true))
                    {foreach(ulong entry in next)writer.WriteLine(entry.ToString(CultureInfo.InvariantCulture));}
                });
                importBans.Clear();foreach(ulong entry in next)importBans.Add(entry);
                if(ban)
                {
                    string error;var target=ResolveModerationPlayer(id.ToString(CultureInfo.InvariantCulture),out error);
                    if(target!=null)CancelTargetWork(target);
                }
                AuditResult(actor,id,ban?"ban":"unban","success");
                AdminReply(actor,(ban?"Import-banned ":"Import-unbanned ")+id+". Native Rust tattoo tools are unaffected.");
            }
            catch(Exception ex){AdminReply(actor,"Ban update failed: "+ex.Message);AuditResult(actor,id,ban?"ban":"unban","failed");}
        }
        private static bool ValidAdminTexture(byte[] data,int region)
        {
            return data!=null && (data.Length==0 || (data.Length<=NativeLimit(region)
                && ImageProcessing.IsValidPNG(data,region==0?512:2048,region==0?512:1024)));
        }
        private void AdminApply(BasePlayer actor,BasePlayer target,byte[] head,byte[] body,string action,uint baseHead,uint baseBody,Editor keep=null)
        {
            if(!CanModerate(actor)||(keep!=null&&(!EditorAllowed(actor,keep)||keep.Target!=target)))return;
            if(!TargetReady(target)){AdminReply(actor,"Target unavailable: must be alive, spawned and outside the native tattoo editor.");return;}
            ulong id=target.userID;
            if(target.tattooHeadCrc!=baseHead||target.tattooBodyCrc!=baseBody)
            {AdminReply(actor,"Target tattoos changed during the operation. Retry.");return;}
            try
            {
                byte[] oldHead=Existing(target,0),oldBody=Existing(target,1);
                if(head==null)head=oldHead;if(body==null)body=oldBody;
                if(!ValidAdminTexture(head,0)||!ValidAdminTexture(body,1))
                    throw new InvalidDataException("Native PNG validation failed; no change made.");
                uint h=head.Length==0?0U:FileStorage.ComputeCrc(head),b=body.Length==0?0U:FileStorage.ComputeCrc(body);
                if((h==0&&head.Length!=0)||(b==0&&body.Length!=0))throw new InvalidDataException("Invalid texture CRC.");
                if(h==baseHead&&b==baseBody){AdminReply(actor,"Target already has the requested tattoos.");return;}
                if(!ValidAdminTexture(oldHead,0)||!ValidAdminTexture(oldBody,1))
                    throw new InvalidDataException("Existing texture cannot be safely backed up.");
                Audit(actor,id,action,"requested old="+baseHead+"/"+baseBody+" new="+h+"/"+b);
                SaveBackup(id,oldHead,oldBody);
                // Closing the target's editor discards all pending previews and undo history.
                // Do not cancel this administrative import itself.
                CloseTargetEditors(target,keep);
                target.ApplyTattoo(ReferenceEquals(actor,null)?target:actor,head,body);
                if(target.tattooHeadCrc!=h||target.tattooBodyCrc!=b)
                {
                    AuditResult(actor,id,action,"native-result-mismatch actual="+target.tattooHeadCrc+"/"+target.tattooBodyCrc);
                    AdminReply(actor,"Native result differs from request. Previous textures are backed up; inspect before restoring.");return;
                }
                AuditResult(actor,id,action,"success");
                AdminReply(actor,"Tattoo "+action+" completed for "+id+". Previous textures backed up.");
                if(target.IsConnected&&target!=actor)SendReply(target,"Your tattoos were modified by a server moderator.");
            }
            catch(Exception ex)
            {
                AuditResult(actor,id,action,"failed");
                AdminReply(actor,"Tattoo moderation failed: "+ex.GetBaseException().Message);
            }
        }
        private const string AdminHelp="TattooSignArtist moderation\n"
            +"clear <player> <head|body|both>\ninspect <player>\nbackups <player>\nrestore <player> [backup-id]\n"
            +"ban <player|SteamID64>\nunban <player|SteamID64>\n"
            +"set <player> head|body <url> [fit|stretch|crop] [background]\n"
            +"set <player> both <head-url> <body-url> [mode] [background]\n"
            +"cancel <player>\nedit <player> (in-game visual editor)\nnative <player> (experimental native 3D, nearby)\ngui\nUse /tsil admin ... or tattoosignartist.admin ... in console.";
        [ConsoleCommand("tattoosignartist.admin")]
        private void AdminConsole(ConsoleSystem.Arg arg)
        {
            BasePlayer actor=arg.Player();
            // A client connection without a valid player must never become server console.
            if(ReferenceEquals(actor,null)&&arg.Connection!=null){arg.ReplyWith("Access denied.");return;}
            if(!CanModerate(actor)){arg.ReplyWith("Tattoo moderation permission required.");return;}
            var args=new string[arg.Args?.Length??0];for(int i=0;i<args.Length;i++)args[i]=arg.GetString(i,"");
            if(!ReferenceEquals(actor,null)){HandleAdmin(actor,args);return;}
            var previous=consoleModerationReply;
            consoleModerationReply=message=>arg.ReplyWith(message);
            try{HandleAdmin(null,args);}
            finally{consoleModerationReply=previous;}
        }
        private void HandleAdmin(BasePlayer actor,string[] args)
        {
            if(!CanModerate(actor)){AdminReply(actor,"Tattoo moderation requires "+AdminPerm+".");return;}
            string op=args.Length==0?"help":args[0].ToLowerInvariant();
            if(op=="help"){AdminReply(actor,AdminHelp);return;}
            if(op=="gui"){if(ReferenceEquals(actor,null))AdminReply(actor,"GUI requires an in-game moderator.");else OpenModeration(actor);return;}
            if(args.Length<2){AdminReply(actor,AdminHelp);return;}
            string error;
            ulong id;
            BasePlayer target=null;
            if((op=="ban"||op=="unban")&&SteamId(args[1],out id))
            {if(args.Length!=2){AdminReply(actor,AdminHelp);return;}SetImportBan(actor,id,op=="ban");return;}
            target=ResolveModerationPlayer(args[1],out error);
            if(target==null){AdminReply(actor,error);return;}
            id=target.userID;
            if(op=="native"&&args.Length==2)
            {
                if(ReferenceEquals(actor,null))AdminReply(actor,"Native 3D requires an in-game moderator.");
                else StartNativeEditor(actor,target,true);
                return;
            }
            if(op=="edit"&&args.Length==2)
            {
                if(ReferenceEquals(actor,null))AdminReply(actor,"Visual editing requires an in-game moderator.");
                else OpenRemoteEditor(actor,target);
                return;
            }
            if(op=="backups"&&args.Length==2)
            {
                try
                {
                    var files=HistoryFiles(id);string msg="Backups for "+id+": "+(File.Exists(BackupPath(id))?"latest available":"no latest backup");
                    foreach(string file in files)msg+="\n"+Path.GetFileNameWithoutExtension(file)+" UTC";
                    AdminReply(actor,msg+"\nRestore: /tsil admin restore <player> [backup-id]");
                }
                catch(Exception ex){AdminReply(actor,"Backup listing failed: "+ex.GetBaseException().Message);}
                return;
            }
            if(op=="inspect"&&args.Length==2)
            {
                AdminReply(actor,"Player "+id+" ("+(target.IsConnected?"online":"sleeping")+") | head CRC="+target.tattooHeadCrc
                    +" | body CRC="+target.tattooBodyCrc+" | plugin import ban="+ImportBanned(id)
                    +" | backup="+File.Exists(BackupPath(id))+" | active import="+jobs.ContainsKey(id)+" | moderator editing="+RemoteLocked(id));return;
            }
            if((op=="ban"||op=="unban")&&args.Length==2){SetImportBan(actor,id,op=="ban");return;}
            if(op=="cancel"&&args.Length==2){CancelTargetWork(target);AdminReply(actor,NativeBusy(id)?"Plugin imports cancelled. A native tattoo session must be finished or discarded in Rust before further changes.":"Target editor closed and pending import cancelled.");return;}
            if(!TargetReady(target)){AdminReply(actor,"Target must be alive, spawned and outside the native tattoo editor.");return;}
            if(op=="clear"&&args.Length==3)
            {
                string part=args[2].ToLowerInvariant();
                if(part!="head"&&part!="body"&&part!="both"){AdminReply(actor,AdminHelp);return;}
                CancelTargetWork(target);
                AdminApply(actor,target,part=="body"?null:Empty,part=="head"?null:Empty,"clear-"+part,target.tattooHeadCrc,target.tattooBodyCrc);return;
            }
            if(op=="restore"&&(args.Length==2||args.Length==3))
            {
                try
                {
                    byte[] head,body;if(args.Length==2)LoadBackup(id,out head,out body);else ReadBackupFile(ArchivedBackupPath(id,args[2]),out head,out body);
                    if(!ValidAdminTexture(head,0)||!ValidAdminTexture(body,1))throw new InvalidDataException("Invalid backup texture.");
                    CancelTargetWork(target);
                    AdminApply(actor,target,head,body,"restore",target.tattooHeadCrc,target.tattooBodyCrc);
                }
                catch(Exception ex){AdminReply(actor,"Restore unavailable: "+ex.Message);}
                return;
            }
            if(op!="set"||args.Length<4){AdminReply(actor,AdminHelp);return;}
            Uri hu=null,bu=null;int options=4;string region=args[2].ToLowerInvariant();
            if(region=="head"){if(!TryUrl(args[3],out hu)){AdminReply(actor,"Invalid public HTTPS head image URL.");return;}}
            else if(region=="body"){if(!TryUrl(args[3],out bu)){AdminReply(actor,"Invalid public HTTPS body image URL.");return;}}
            else if(region=="both"&&args.Length>=5)
            {if(!TryUrl(args[3],out hu)||!TryUrl(args[4],out bu)){AdminReply(actor,"Invalid public HTTPS image URL.");return;}options=5;}
            else{AdminReply(actor,AdminHelp);return;}
            string mode=settings.ResizeMode;Color32 background;TryBackground(settings.BackgroundColor,out background);
            bool seenMode=false,seenBg=false;
            for(int i=options;i<args.Length;i++)
            {
                string m;Color32 c;
                if(!seenMode&&TryMode(args[i],out m)){mode=m;seenMode=true;}
                else if(!seenBg&&TryBackground(args[i],out c)){background=c;seenBg=true;}
                else{AdminReply(actor,"Invalid or duplicate resize/background option.");return;}
            }
            if(jobs.ContainsKey(id)){AdminReply(actor,"Target import is active. Use admin cancel, then retry.");return;}
            if(jobs.Count>=settings.MaxConcurrentImports){AdminReply(actor,"Server import limit reached.");return;}
            CloseTargetEditors(target);
            var job=new Job{Admin=true,Actor=actor,BaseHead=target.tattooHeadCrc,BaseBody=target.tattooBodyCrc,ResizeMode=mode,Background=background};
            jobs[id]=job;
            AdminReply(actor,"Downloading tattoo for "+id+"...");
            try{job.Routine=ServerMgr.Instance.StartCoroutine(Import(target,id,job,hu,bu));}
            catch(Exception ex){jobs.Remove(id);DisposeRequest(job);AdminReply(actor,"Could not start import: "+ex.Message);}
        }
        private void CloseModeration(BasePlayer actor)
        {
            if(actor==null)return;
            moderationUi.Remove(actor.userID);
            if(actor.IsConnected)CuiHelper.DestroyUi(actor,ModRoot);
        }
        private void OpenModeration(BasePlayer actor,ulong selected=0)
        {
            if(!CanModerate(actor)||actor==null)return;
            if(NativeBusy(actor.userID)){AdminReply(actor,"Finish or discard the native session before opening moderation.");return;}
            CloseEditor(actor);CloseModeration(actor);
            var ui=new ModerationUi{Player=actor,Owner=actor.userID,Target=selected,Last=Time.realtimeSinceStartup,Mode=settings.ResizeMode};
            if(selected!=0)
            {
                var players=ModerationPlayers();
                for(int i=0;i<players.Count;i++)if(players[i].userID==selected){ui.Page=i/10;break;}
            }
            moderationUi[actor.userID]=ui;DrawModeration(actor,ui);
        }
        private static string ModCmd(ModerationUi ui,string command){return "tsa.moderation "+ui.Token+" "+command;}
        private void ModLabel(CuiElementContainer c,string text,float x,float y,float w,float h,int size=14)
        {
            c.Add(new CuiLabel{Text={Text=text,FontSize=size,Align=TextAnchor.MiddleLeft,Color="0.89 0.93 0.96 1"},RectTransform={AnchorMin=A(x,y),AnchorMax=A(x+w,y+h)}},ModRoot);
        }
        private void ModButton(CuiElementContainer c,ModerationUi ui,string label,string command,float x,float y,float w,float h,bool danger=false)
        {
            c.Add(new CuiButton{Button={Color=danger?"0.53 0.22 0.20 1":"0.18 0.31 0.36 1",Command=ModCmd(ui,command)},
                Text={Text=label,FontSize=13,Align=TextAnchor.MiddleCenter},RectTransform={AnchorMin=A(x,y),AnchorMax=A(x+w,y+h)}},ModRoot);
        }
        private void ModInput(CuiElementContainer c,ModerationUi ui,string field,string value,float y)
        {
            string name=ModRoot+"."+field;
            c.Add(new CuiPanel{Image={Color="0.12 0.17 0.21 1"},RectTransform={AnchorMin=A(.42f,y),AnchorMax=A(.95f,y+.052f)}},ModRoot,name);
            c.Add(new CuiElement{Parent=name,Components={new CuiInputFieldComponent{Text=value,Command=ModCmd(ui,field),CharsLimit=2048,FontSize=13,Align=TextAnchor.MiddleLeft,Color="0.94 0.96 1 1",NeedsKeyboard=true},new CuiRectTransformComponent{AnchorMin="0.02 0",AnchorMax="0.98 1"}}});
        }
        private static string SafeDisplay(string name)
        {
            name=(name??"Unknown").Replace("<","").Replace(">","").Replace("\n"," ").Replace("\r"," ");
            return name.Length>28?name.Substring(0,28):name;
        }
        private void DrawModeration(BasePlayer actor,ModerationUi ui)
        {
            if(!CanModerate(actor)||actor==null)return;
            ui.Token=Guid.NewGuid().ToString("N");
            CuiHelper.DestroyUi(actor,ModRoot);
            var c=new CuiElementContainer();
            c.Add(new CuiPanel{Image={Color="0.075 0.095 0.12 0.98"},RectTransform={AnchorMin="0.10 0.10",AnchorMax="0.90 0.90"},CursorEnabled=true,KeyboardEnabled=true},"Overlay",ModRoot);
            ModLabel(c,"TATTOO SIGN ARTIST / MODERATION",.035f,.91f,.77f,.065f,20);
            ModButton(c,ui,"CLOSE","close",.86f,.92f,.10f,.05f);
            var allPlayers=ModerationPlayers();var players=new List<BasePlayer>();
            foreach(var p in allPlayers)
            {
                if(ui.Filter=="online"&&!p.IsConnected||ui.Filter=="sleeping"&&p.IsConnected)continue;
                if(ui.Search.Length>0&&(p.displayName??"").IndexOf(ui.Search,StringComparison.OrdinalIgnoreCase)<0&&p.UserIDString.IndexOf(ui.Search,StringComparison.Ordinal)<0)continue;
                players.Add(p);
            }
            int maxPage=Math.Max(0,(players.Count-1)/10);ui.Page=Math.Max(0,Math.Min(maxPage,ui.Page));
            ModLabel(c,"SEARCH USERNAME / STEAMID",.035f,.85f,.35f,.035f,13);
            c.Add(new CuiPanel{Image={Color="0.13 0.17 0.21 1"},RectTransform={AnchorMin=A(.035f,.803f),AnchorMax=A(.385f,.845f)}},ModRoot,"TSA.ModSearch");
            c.Add(new CuiElement{Parent="TSA.ModSearch",Components={new CuiInputFieldComponent{Text=ui.Search,Command=ModCmd(ui,"search"),CharsLimit=64,FontSize=13,Align=TextAnchor.MiddleLeft,Color="0.94 0.96 1 1",NeedsKeyboard=true},new CuiRectTransformComponent{AnchorMin="0.02 0",AnchorMax="0.98 1"}}});
            ModButton(c,ui,"ALL","filter all",.035f,.754f,.108f,.04f);
            ModButton(c,ui,"ONLINE","filter online",.15f,.754f,.108f,.04f);
            ModButton(c,ui,"SLEEPING","filter sleeping",.265f,.754f,.12f,.04f);
            for(int i=0;i<10&&ui.Page*10+i<players.Count;i++)
            {
                var p=players[ui.Page*10+i];
                ModButton(c,ui,(p.userID==ui.Target?"* ":"")+SafeDisplay(p.displayName)+(p.IsConnected?"":" [sleeping]"),"select "+p.userID,.035f,.705f-i*.053f,.35f,.046f);
            }
            ModButton(c,ui,"<","prev",.035f,.13f,.085f,.05f);
            ModLabel(c,(ui.Page+1)+" / "+(maxPage+1),.14f,.13f,.14f,.05f);
            ModButton(c,ui,">","next",.30f,.13f,.085f,.05f);
            BasePlayer target=null;foreach(var p in allPlayers)if(p.userID==ui.Target){target=p;break;}
            if(target!=null)
            {
                ModLabel(c,SafeDisplay(target.displayName)+" / "+target.userID,.42f,.83f,.53f,.055f,16);
                ModLabel(c,"Head tattoos: "+(target.tattooHeadCrc==0?"None":"Present")+"    Body tattoos: "+(target.tattooBodyCrc==0?"None":"Present"),.42f,.775f,.53f,.05f);
                ModLabel(c,"Import ban: "+ImportBanned(target.userID)+"    Backup: "+File.Exists(BackupPath(target.userID)),.42f,.73f,.53f,.045f);
                ModButton(c,ui,"CLEAR HEAD","clear head",.42f,.665f,.17f,.052f,true);
                ModButton(c,ui,"CLEAR BODY","clear body",.60f,.665f,.17f,.052f,true);
                ModButton(c,ui,"CLEAR BOTH","clear both",.78f,.665f,.17f,.052f,true);
                ModButton(c,ui,"RESTORE","restore",.42f,.603f,.17f,.052f);
                ModButton(c,ui,ImportBanned(target.userID)?"UNBAN":"BAN IMPORT",ImportBanned(target.userID)?"unban":"ban",.60f,.603f,.17f,.052f,true);
                ModButton(c,ui,"CANCEL JOB","cancel",.78f,.603f,.17f,.052f);
                ModLabel(c,"HEAD IMAGE URL (press Enter to save)",.42f,.545f,.53f,.045f);
                ModInput(c,ui,"headurl",ui.Head,.49f);
                ModLabel(c,"BODY IMAGE URL (press Enter to save)",.42f,.44f,.53f,.045f);
                ModInput(c,ui,"bodyurl",ui.Body,.385f);
                ModLabel(c,"Resize: "+ui.Mode,.42f,.335f,.53f,.045f);
                ModButton(c,ui,"FIT","mode fit",.42f,.28f,.17f,.05f);
                ModButton(c,ui,"STRETCH","mode stretch",.60f,.28f,.17f,.05f);
                ModButton(c,ui,"CROP","mode crop",.78f,.28f,.17f,.05f);
                ModButton(c,ui,"SET HEAD","set head",.42f,.205f,.17f,.055f);
                ModButton(c,ui,"SET BODY","set body",.60f,.205f,.17f,.055f);
                ModButton(c,ui,"SET BOTH","set both",.78f,.205f,.17f,.055f);
                ModButton(c,ui,"VISUAL EDITOR","edit",.42f,.13f,.22f,.052f);
                if(settings.EnableNative3D)ModButton(c,ui,"NATIVE 3D","native",.65f,.13f,.15f,.052f);
                ModButton(c,ui,"INSPECT","inspect",.81f,.13f,.14f,.052f);
                if(ui.Pending!=null&&Time.realtimeSinceStartup<=ui.PendingUntil)
                {
                    ModLabel(c,"Confirm "+ui.Pending[0]+" for selected player?",.42f,.085f,.53f,.04f,12);
                    ModButton(c,ui,"CONFIRM","confirm",.42f,.04f,.17f,.04f,true);
                    ModButton(c,ui,"CANCEL","dismiss",.60f,.04f,.17f,.04f);
                }
                else
                {
                    ui.Pending=null;
                    ModButton(c,ui,"BACKUPS","backups",.42f,.07f,.17f,.045f);
                    ModLabel(c,"Administrative changes are backed up.",.60f,.07f,.35f,.045f,12);
                }
            }
            else ModLabel(c,"Select a player on the left.",.42f,.75f,.53f,.07f,16);
            ModLabel(c,"Made by Snus",.84f,.015f,.15f,.04f,12);
            CuiHelper.AddUi(actor,c);
        }
        private void RequestModerationAction(BasePlayer actor,ModerationUi ui,string[] args)
        {
            if(!CanModerate(actor))return;
            if(!settings.ConfirmModerationActions){HandleAdmin(actor,args);return;}
            string error;var target=ResolveModerationPlayer(ui.Target.ToString(CultureInfo.InvariantCulture),out error);
            if(target==null){AdminReply(actor,error);return;}
            ui.Pending=args;ui.PendingTarget=ui.Target;ui.PendingHead=target.tattooHeadCrc;ui.PendingBody=target.tattooBodyCrc;ui.PendingUntil=Time.realtimeSinceStartup+30f;
        }
        private void ConfirmModerationAction(BasePlayer actor,ModerationUi ui)
        {
            var args=ui.Pending;ui.Pending=null;
            if(args==null||!CanModerate(actor)||ui.PendingTarget!=ui.Target||Time.realtimeSinceStartup>ui.PendingUntil)
            {AdminReply(actor,"Confirmation expired. Select the action again.");return;}
            string error;var target=ResolveModerationPlayer(ui.Target.ToString(CultureInfo.InvariantCulture),out error);
            if(target==null||target.tattooHeadCrc!=ui.PendingHead||target.tattooBodyCrc!=ui.PendingBody)
            {AdminReply(actor,"Target or tattoo state changed. Inspect and select the action again.");return;}
            HandleAdmin(actor,args);
        }
        [ConsoleCommand("tsa.moderation")]
        private void ModerationInput(ConsoleSystem.Arg arg)
        {
            var actor=arg.Player();ModerationUi ui;
            if(actor==null||!CanModerate(actor)||!moderationUi.TryGetValue(actor.userID,out ui)||arg.GetString(0,"")!=ui.Token)return;
            ui.Last=Time.realtimeSinceStartup;
            string op=arg.GetString(1,""),v=arg.GetString(2,"");
            if(op=="close"){CloseModeration(actor);return;}
            if(op=="headurl"||op=="bodyurl")
            {if(v.Length<=2048){if(op=="headurl")ui.Head=v;else ui.Body=v;ui.Pending=null;}return;}
            if(op=="confirm"){ConfirmModerationAction(actor,ui);if(moderationUi.ContainsKey(actor.userID))DrawModeration(actor,ui);return;}
            ui.Pending=null;
            if(op=="dismiss"){DrawModeration(actor,ui);return;}
            if(op=="search")
            {
                var words=new List<string>();for(int i=2;i<(arg.Args?.Length??0);i++)words.Add(arg.GetString(i,""));
                string search=string.Join(" ",words.ToArray()).Trim();ui.Search=search.Length>64?search.Substring(0,64):search;ui.Page=0;ui.Target=0;
            }
            else if(op=="filter"&&(v=="all"||v=="online"||v=="sleeping")){ui.Filter=v;ui.Page=0;ui.Target=0;}
            else if(op=="prev")ui.Page--;
            else if(op=="next")ui.Page++;
            else if(op=="select")
            {
                ulong id;if(SteamId(v,out id)){ui.Target=id;ui.Head=ui.Body="";}
            }
            else if(op=="mode"){string mode;if(TryMode(v,out mode))ui.Mode=mode;}
            else if(ui.Target!=0)
            {
                string id=ui.Target.ToString(CultureInfo.InvariantCulture);
                if(op=="clear"&&(v=="head"||v=="body"||v=="both"))RequestModerationAction(actor,ui,new[]{op,id,v});
                else if(op=="restore"||op=="ban"||op=="unban")RequestModerationAction(actor,ui,new[]{op,id});
                else if(op=="edit"||op=="native"||op=="inspect"||op=="cancel"||op=="backups")HandleAdmin(actor,new[]{op,id});
                else if(op=="set"&&(v=="head"||v=="body"||v=="both"))
                {
                    if(v=="both")RequestModerationAction(actor,ui,new[]{op,id,v,ui.Head,ui.Body,ui.Mode});
                    else RequestModerationAction(actor,ui,new[]{op,id,v,v=="head"?ui.Head:ui.Body,ui.Mode});
                }
            }
            if(moderationUi.ContainsKey(actor.userID))DrawModeration(actor,ui);
        }

        private bool Allowed(BasePlayer p)
        {
            return !stopping && PersonalPermission(p) && !RemoteLocked(p.userID) && !NativeBusy(p.userID);
        }

        private bool Ready(BasePlayer p)
        {
            if (!Allowed(p)) return false;
            if (p.net == null || FileStorage.server == null || p.IsDead() || p.HasTattooArtist())
            {
                SendReply(p, "Tattoo unavailable: leave the tattoo editor and be alive and connected.");
                return false;
            }
            return true;
        }

        [ChatCommand("tsil")]
        private void ChatImport(BasePlayer p, string cmd, string[] args) { Handle(p, args); }

        [ConsoleCommand("tattoosignartist.import")]
        private void ConsoleImport(ConsoleSystem.Arg arg)
        {
            BasePlayer p = arg.Player();
            if (p == null) { Puts("Run from an authorized player's F1 console; for moderation use tattoosignartist.admin."); return; }
            var args = new string[arg.Args?.Length ?? 0];
            for (int i = 0; i < args.Length; i++)
                args[i] = arg.GetString(i, string.Empty);
            Handle(p, args);
        }

        private void Handle(BasePlayer p, string[] args)
        {
            if (args != null && args.Length > 0 && args[0].Equals("admin", StringComparison.OrdinalIgnoreCase))
            { var adminArgs = new string[args.Length-1]; Array.Copy(args,1,adminArgs,0,adminArgs.Length); HandleAdmin(p, adminArgs); return; }
            if(p!=null&&args!=null&&args.Length==2&&args[0].Equals("native",StringComparison.OrdinalIgnoreCase)&&args[1].Equals("status",StringComparison.OrdinalIgnoreCase)){NativeStatus(p);return;}
            if (!Allowed(p))
            {
                if(p!=null)SendReply(p,NativeBusy(p.userID)?"Finish or discard the active Native 3D session first.":RemoteLocked(p.userID)?"Your tattoo is being edited by a moderator. Personal imports are temporarily locked.":ImportBanned(p.userID)?"TattooSignArtist: personal imports are restricted.":"TattooSignArtist: personal imports require tattoosignartist.use or the configured Rust admin exemption.");
                return;
            }
            string mode = args == null || args.Length == 0 ? "help" : args[0].ToLowerInvariant();
            if (mode == "perf" || mode == "cache" || mode == "benchmark") { PerformanceCommand(p,args); return; }
            if (mode == "debug" && !CanModerate(p)) { SendReply(p, "Server diagnostics require "+AdminPerm+"."); return; }
            if (mode == "gui" || mode == "editor") { OpenEditor(p); return; }
            if (mode == "native" && args.Length==1) { StartNativeEditor(p,p,false); return; }
            if (mode == "region") { ConfigureRegion(p, args); return; }
            if (mode == "help")
            {
                SendReply(p,
                    "TattooSignArtist 0.8.0\n" +
                    "/tsil gui (Creative Studio) | /tsil native | /tsil native status | /tsil region list | /tsil admin help\n" +
                    "/tsil head <image URL> [fit|stretch|crop] [transparent|#RRGGBB]\n" +
                    "/tsil body <image URL> [fit|stretch|crop] [transparent|#RRGGBB]\n" +
                    "/tsil both <head URL> <body URL> [mode] [background]\n" +
                    "/tsil clear head|body|both\n" +
                    "/tsil cancel | status | debug | perf | benchmark | cache [clear]\n" +
                    "Single-region imports preserve the other region. Public HTTPS image URLs and HTTPS redirects supported. " +
                    "Head 512x512; body 2048x1024. Defaults: " + settings.ResizeMode + ", " + settings.BackgroundColor + ".");
                return;
            }
            if (mode == "status" || mode == "debug")
            {
                SendReply(p, "v0.8.0; resize=" + settings.ResizeMode + "; background=" + settings.BackgroundColor + "; auto-resize=" + settings.AutoResizeImages + "; active imports: " + jobs.Count + "/" + settings.MaxConcurrentImports + "; yours: " + jobs.ContainsKey(p.userID) + "; head CRC: " + p.tattooHeadCrc + "; body CRC: " + p.tattooBodyCrc);
                if (mode == "debug")
                    Puts("Native API: " + typeof(BasePlayer).Assembly.FullName + "; player=" + p.UserIDString + "; head CRC=" + p.tattooHeadCrc + "; body CRC=" + p.tattooBodyCrc + "; tattoo editor=" + p.HasTattooArtist());
                return;
            }
            if (mode == "cancel")
            {
                Job job;
                if (!jobs.TryGetValue(p.userID, out job)) { SendReply(p, "No active import."); return; }
                Cancel(job); SendReply(p, "Import cancelled."); return;
            }
            if (!Ready(p)) return;
            if (jobs.ContainsKey(p.userID)) { SendReply(p, "An import is already active."); return; }

            bool clear = mode == "clear";
            Uri head = null, body = null;
            bool changeHead = false, changeBody = false;
            int optionStart = 0;
            string resizeMode = settings.ResizeMode;
            Color32 background;
            TryBackground(settings.BackgroundColor, out background);
            if (clear && args.Length == 2)
            {
                string part = args[1].ToLowerInvariant();
                changeHead = part == "head" || part == "both";
                changeBody = part == "body" || part == "both";
                if (!changeHead && !changeBody) { SendReply(p, "Usage: /tsil clear head|body|both"); return; }
            }
            else if (mode == "both" && args.Length >= 3)
            {
                if (!TryUrl(args[1], out head) || !TryUrl(args[2], out body)) { BadUrl(p); return; }
                changeHead = changeBody = true; optionStart = 3;
            }
            else if ((mode == "head" || mode == "body") && args.Length >= 2)
            {
                Uri uri;
                if (!TryUrl(args[1], out uri)) { BadUrl(p); return; }
                if (mode == "head") { head = uri; changeHead = true; }
                else { body = uri; changeBody = true; }
                optionStart = 2;
            }
            else { SendReply(p, "Invalid usage. /tsil help"); return; }

            if (!clear)
            {
                bool seenMode = false, seenBackground = false;
                for (int i = optionStart; i < args.Length; i++)
                {
                    string opt = args[i];
                    string parsedMode;
                    Color32 parsedBackground;
                    if (opt.Equals("replace", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seenMode && TryMode(opt, out parsedMode)) { resizeMode = parsedMode; seenMode = true; }
                    else if (!seenBackground && TryBackground(opt, out parsedBackground)) { background = parsedBackground; seenBackground = true; }
                    else { SendReply(p, "Invalid or duplicate option: " + opt + ". Use fit, stretch, crop, transparent or #RRGGBB."); return; }
                }
            }
            if (!clear && jobs.Count >= settings.MaxConcurrentImports) { SendReply(p, "Server import limit reached. Try again later."); return; }
            float now = Time.realtimeSinceStartup, last;
            if (cooldown.TryGetValue(p.userID, out last) && now - last < settings.CooldownSeconds) { SendReply(p, "Import cooldown is active."); return; }
            cooldown[p.userID] = now;
            if (clear) { Apply(p, changeHead ? Empty : null, changeBody ? Empty : null); return; }

            var task = new Job { ResizeMode = resizeMode, Background = background };
            jobs[p.userID] = task;
            SendReply(p, "Downloading image texture(s)...");
            try { task.Routine = ServerMgr.Instance.StartCoroutine(Import(p, p.userID, task, head, body)); }
            catch (Exception ex)
            {
                jobs.Remove(p.userID);
                DisposeRequest(task);
                PrintWarning("Could not start import: " + ex.Message);
                SendReply(p, "Could not start import.");
            }
        }

        private bool TryUrl(string input, out Uri uri)
        {
            return Uri.TryCreate(input, UriKind.Absolute, out uri) && IsHttpsUrl(uri);
        }

        private bool IsHttpsUrl(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.Port <= 0 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (uri.HostNameType != UriHostNameType.Dns && uri.HostNameType != UriHostNameType.IPv4 && uri.HostNameType != UriHostNameType.IPv6) return false;
            string host = uri.IdnHost.TrimEnd('.');
            return !string.IsNullOrEmpty(host) && (settings.AllowAllHttpsHosts || allowedHosts.Contains(host));
        }

        private void BadUrl(BasePlayer p)
        {
            SendReply(p, "Use a public HTTPS URL that returns an image file. HTTP and URLs containing credentials are not supported.");
        }

        private static bool IsPublicAddress(IPAddress address)
        {
            if (address == null || IPAddress.IsLoopback(address)) return false;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                    (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                    (b[0] == 169 && b[1] == 254) ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && (b[2] == 0 || b[2] == 2)) || (b[1] == 88 && b[2] == 99))) ||
                    (b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100))) ||
                    (b[0] == 203 && b[1] == 0 && b[2] == 113));
            }
            if (address.AddressFamily != AddressFamily.InterNetworkV6 || (b[0] & 0xe0) != 0x20) return false;
            return !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))) &&
                !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x3f && b[1] == 0xff);
        }

        private static bool PublicAddresses(IPAddress[] addresses)
        {
            if (addresses == null || addresses.Length == 0) return false;
            foreach (IPAddress address in addresses) if (!IsPublicAddress(address)) return false;
            return true;
        }

        private static bool IsRedirect(long status)
        {
            return status == 301 || status == 302 || status == 303 || status == 307 || status == 308;
        }

        private static int NativeLimit(int region)
        {
            return 29 + (region == 0 ? 512 * 512 * 4 : 2048 * 1024 * 4);
        }
        private int DownloadLimit(int region) { return settings.MaxDownloadBytes; }

        private IEnumerator Import(BasePlayer p, ulong id, Job job, Uri head, Uri body)
        {
            byte[][] images = new byte[2][];
            try
            {
                Uri[] urls = { head, body };
                for (int i = 0; i < 2; i++)
                {
                    if (urls[i] == null) continue;
                    if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                    string error = null;
                    string info = null;
                    byte[] raw = null;
                    string contentType = null;
                    Uri current = urls[i];
                    int redirects = 0;
                    float deadline = Time.realtimeSinceStartup + settings.TimeoutSeconds;
                    while (true)
                    {
                        if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                        if (Time.realtimeSinceStartup >= deadline) { error = "Download timed out."; break; }
                        if (!IsHttpsUrl(current)) { error = "Redirect destination is not an allowed HTTPS URL."; break; }

                        string host = current.IdnHost.Trim('[', ']').TrimEnd('.');
                        IPAddress literal;
                        if (IPAddress.TryParse(host, out literal))
                        {
                            if (!IsPublicAddress(literal)) { error = "Non-public network destinations are blocked."; break; }
                        }
                        else
                        {
                            Task<IPAddress[]> lookup = null;
                            try { lookup = Dns.GetHostAddressesAsync(host); }
                            catch (Exception) { error = "Could not resolve image host."; }
                            if (lookup == null) break;
                            lookup.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                            while (!lookup.IsCompleted)
                            {
                                if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                                if (Time.realtimeSinceStartup >= deadline) break;
                                yield return null;
                            }
                            if (!lookup.IsCompleted) { error = "DNS lookup timed out."; break; }
                            if (lookup.IsFaulted || lookup.IsCanceled) { error = "Could not resolve image host."; break; }
                            if (!PublicAddresses(lookup.Result)) { error = "Host resolves to a non-public network address."; break; }
                        }

                        UnityWebRequestAsyncOperation op = null;
                        try
                        {
                            job.Handler = new BoundedDownload(DownloadLimit(i));
                            job.Request = new UnityWebRequest(current.AbsoluteUri, "GET");
                            job.Request.downloadHandler = job.Handler;
                            job.Request.redirectLimit = 0;
                            job.Request.timeout = Math.Max(1, (int)Math.Ceiling(deadline - Time.realtimeSinceStartup));
                            job.Request.SetRequestHeader("Accept", "image/png, image/jpeg, image/*;q=0.9, */*;q=0.1");
                            op = job.Request.SendWebRequest();
                        }
                        catch (Exception ex) { error = "Cannot start download: " + ex.Message; }
                        if (op == null) { DisposeRequest(job); break; }

                        while (!op.isDone)
                        {
                            if (job.Cancelled || !ImportAllowed(p, job)) { Cancel(job); yield break; }
                            if (Time.realtimeSinceStartup >= deadline)
                            {
                                job.Request.Abort();
                                error = "Download timed out.";
                                break;
                            }
                            if(job.Editor!=null&&Time.realtimeSinceStartup-job.Editor.LastProgress>=.5f)
                            {
                                var edit=job.Editor;edit.LastProgress=Time.realtimeSinceStartup;edit.Last=edit.LastProgress;
                                float fraction=job.Request.downloadProgress;string percent=fraction>=0&&fraction<=1?Math.Round(fraction*100)+"% | ":"";
                                edit.Message="Downloading: "+percent+(job.Request.downloadedBytes/1024)+" KiB";
                                UpdateEditorStatus(p,edit);
                            }
                            yield return null;
                        }
                        if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                        if (error != null) { DisposeRequest(job); break; }

                        long status = job.Request.responseCode;
                        if (IsRedirect(status))
                        {
                            string location = job.Request.GetResponseHeader("Location");
                            DisposeRequest(job);
                            Uri next;
                            if (redirects >= settings.MaxRedirects) { error = "Too many HTTPS redirects."; break; }
                            if (string.IsNullOrWhiteSpace(location) || !Uri.TryCreate(current, location, out next) || !IsHttpsUrl(next))
                            { error = "Invalid or non-HTTPS redirect destination."; break; }
                            redirects++;
                            current = next;
                            continue;
                        }

                        if (job.Handler.TooLarge) error = "Image exceeds the configured download limit of " + settings.MaxDownloadBytes + " bytes.";
                        else if (job.Request.result != UnityWebRequest.Result.Success || status != 200) error = "HTTP " + status + " (" + job.Request.result + ")";
                        else
                        {
                            contentType = job.Request.GetResponseHeader("Content-Type");
                            raw = job.Handler.ReadBytes();
                        }
                        DisposeRequest(job);
                        break;
                    }
                    if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                    if (raw != null && job.Editor != null)
                    {
                        LoadEditorSource(p, job.Editor, raw);
                        yield break;
                    }
                    if (raw != null)
                    {
                        ImageWork work = PrepareImage(raw, i, job, contentType);
                        raw = null;
                        if (work.Task != null)
                        {
                            while (!work.Task.IsCompleted)
                            {
                                if (!ImportAllowed(p, job)) job.Cancelled = true;
                                yield return null;
                            }
                            if (job.Cancelled || !ImportAllowed(p, job)) yield break;
                            FinishImage(work, i);
                        }
                        images[i] = work.Png;
                        info = work.Info;
                        error = work.Error;
                    }

                    if (images[i] == null)
                    {
                        if (job.Editor != null) job.Editor.Message = "Import failed: " + (error ?? "download failed");
                        ImportReply(p, job, "Import failed: " + (error ?? "download failed"));
                        yield break;
                    }
                    if (!string.IsNullOrEmpty(info)) ImportReply(p, job, info);
                    yield return null;
                }

                if (!job.Cancelled && ImportAllowed(p, job))
                {
                    if (job.Admin) AdminApply(job.Actor, p, images[0], images[1], "set", job.BaseHead, job.BaseBody);
                    else Apply(p, images[0], images[1]);
                }
            }
            finally
            {
                DisposeRequest(job);
                jobs.Remove(id);
                if (job.Admin && job.Cancelled) ImportReply(p, job, "Administrative import cancelled.");
                if (job.Editor != null && editors.ContainsKey(id) && editors[id] == job.Editor)
                { job.Editor.Busy = false; if (job.Cancelled) job.Editor.Message = "Import cancelled. Previous source retained."; if (ImportAllowed(p, job)) { DrawEditor(p, job.Editor); if(!job.Cancelled)ScheduleVisualPreview(p,job.Editor); } }
            }
        }

        private static bool TryMode(string input, out string mode)
        {
            mode = (input ?? "").Trim().ToLowerInvariant();
            if (mode == "crop-to-fill" || mode == "fill") mode = "crop";
            return mode == "fit" || mode == "stretch" || mode == "crop";
        }

        private static bool TryBackground(string input, out Color32 color)
        {
            color = new Color32(0, 0, 0, 0);
            string value = (input ?? "").Trim();
            if (value.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return true;
            if (value.Length != 7 || value[0] != '#') return false;
            uint rgb;
            if (!uint.TryParse(value.Substring(1), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out rgb)) return false;
            color = new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
            return true;
        }

        private sealed class ImageWork
        {
            public Task<byte[]> Task;
            public byte[] Png;
            public string Info, Error, Source;
        }

        // Header preflight before Unity allocates any decoded texture. No graphics device needed.
        private static bool InspectImage(byte[] b, out string format, out int width, out int height, out string error)
        {
            width = height = 0; error = null; format = "unknown";
            if (LooksLikePng(b))
            {
                format = "PNG";
                if (b.Length < 33 || Read32(b, 8) != 13 || Read32(b, 12) != 0x49484452)
                { error = "Invalid PNG header."; return false; }
                uint w = Read32(b, 16), h = Read32(b, 20);
                if (w > int.MaxValue || h > int.MaxValue || w == 0 || h == 0)
                { error = "Invalid PNG dimensions: " + w + "x" + h + "."; return false; }
                width = (int)w; height = (int)h;
                int offset = 8, count = 0; bool idat = false;
                while (offset <= b.Length - 12)
                {
                    uint size = Read32(b, offset), type = Read32(b, offset + 4);
                    if (++count > 8192 || size > (uint)(b.Length - offset - 12)) break;
                    if (type == 0x6163544c || type == 0x6663544c || type == 0x66644154)
                    { error = "Animated PNG is unsupported."; return false; }
                    if (type == 0x49484452 && offset != 8) break;
                    if (Crc(b, offset + 4, (int)size + 4) != Read32(b, offset + 8 + (int)size))
                    { error = "PNG chunk CRC mismatch."; return false; }
                    if (type == 0x49444154) idat = true;
                    offset += (int)size + 12;
                    if (type == 0x49454e44 && size == 0 && offset == b.Length && idat) return true;
                }
                error = "Malformed or truncated PNG."; return false;
            }
            if (b != null && b.Length >= 2 && b[0] == 255 && b[1] == 216)
            {
                format = "JPEG";
                int p = 2;
                while (p < b.Length)
                {
                    if (b[p++] != 255) break;
                    while (p < b.Length && b[p] == 255) p++;
                    if (p >= b.Length) break;
                    int marker = b[p++];
                    if (marker == 0xd9 || marker == 0xda || marker == 0) break;
                    if (marker == 1 || (marker >= 0xd0 && marker <= 0xd7)) continue;
                    if (p > b.Length - 2) break;
                    int len = (b[p] << 8) | b[p + 1];
                    if (len < 2 || len > b.Length - p) break;
                    bool sof = marker >= 0xc0 && marker <= 0xcf && marker != 0xc4 && marker != 0xc8 && marker != 0xcc;
                    if (sof)
                    {
                        if (len < 8) break;
                        height = (b[p + 3] << 8) | b[p + 4];
                        width = (b[p + 5] << 8) | b[p + 6];
                        if (width > 0 && height > 0) return true;
                        break;
                    }
                    p += len;
                }
                error = "Malformed JPEG or missing frame dimensions."; return false;
            }
            if (b != null && b.Length >= 12 && Read32(b, 0) == 0x52494646 && Read32(b, 8) == 0x57454250)
            {
                format = "WebP";
                if (b.Length >= 30 && Read32(b, 12) == 0x56503858) // VP8X
                { width = 1 + b[24] + (b[25] << 8) + (b[26] << 16); height = 1 + b[27] + (b[28] << 8) + (b[29] << 16); }
                else if (b.Length >= 25 && Read32(b, 12) == 0x5650384c && b[20] == 0x2f) // VP8L
                { width = 1 + b[21] + ((b[22] & 63) << 8); height = 1 + (b[22] >> 6) + (b[23] << 2) + ((b[24] & 15) << 10); }
                else if (b.Length >= 30 && Read32(b, 12) == 0x56503820 && b[23] == 0x9d && b[24] == 1 && b[25] == 0x2a) // VP8
                { width = (b[26] | (b[27] << 8)) & 16383; height = (b[28] | (b[29] << 8)) & 16383; }
            }
            else if (b != null && b.Length >= 10 && Read32(b, 0) == 0x47494638)
            { format = "GIF"; width = b[6] | (b[7] << 8); height = b[8] | (b[9] << 8); }
            else if (b != null && b.Length >= 2 && b[0] == 66 && b[1] == 77) format = "BMP";
            else if (b != null && b.Length >= 12 && Read32(b, 4) == 0x66747970) format = "ISO BMFF (AVIF/HEIF or video)";
            error = "Unsupported image format. Use a direct static PNG or JPEG URL (not a share page).";
            return false;
        }

        private ImageWork PrepareImage(byte[] raw, int region, Job job, string contentType)
        {
            var work = new ImageWork();
            int tw = region == 0 ? 512 : 2048, th = region == 0 ? 512 : 1024;
            string format, error; int w, h;
            bool inspected = InspectImage(raw, out format, out w, out h, out error);
            // Do not echo signed URLs or arbitrary response headers into chat.
            string mime = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
            if (format == "unknown" && (mime == "text/html" || mime == "application/xhtml+xml")) format = "HTML";
            work.Source = format + (w > 0 && h > 0 ? " " + w + "x" + h : " (size unknown)");
            if (!inspected) { work.Error = work.Source + ": " + error; return work; }
            if (format == "JPEG" && !settings.AllowJpegInput)
            { work.Error = work.Source + ": JPEG disabled by configuration."; return work; }
            if (w > settings.MaxImageDimension || h > settings.MaxImageDimension || (long)w * h > settings.MaxSourcePixels)
            { work.Error = work.Source + ": exceeds source limits (" + settings.MaxImageDimension + " px per side, " + settings.MaxSourcePixels + " pixels total)."; return work; }
            if (!settings.AutoResizeImages && (w != tw || h != th))
            { work.Error = work.Source + ": resizing disabled; expected " + tw + "x" + th + "."; return work; }
            // Preserve original bytes only for exact native textures with no background override.
            if (format == "PNG" && w == tw && h == th && job.Background.a == 0 && ValidateNativePng(raw, region, out error))
            { work.Png = raw; work.Info = work.Source + " -> native PNG (no resize needed)."; return work; }
            Texture2D source = null;
            try
            {
                source = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!source.LoadImage(raw, false))
                { work.Error = work.Source + ": Unity could not decode the image."; return work; }
                if (source.width != w || source.height != h)
                { work.Error = work.Source + ": decoded size differs from header."; return work; }
                Color32[] pixels = source.GetPixels32();
                if (pixels == null || pixels.Length != w * h)
                { work.Error = work.Source + ": unexpected decoded pixel count."; return work; }
                string mode = job.ResizeMode;
                Color32 bg = job.Background;
                work.Info = work.Source + " -> PNG " + tw + "x" + th + " (" + mode + ", " +
                    (bg.a == 0 ? "transparent" : "#" + bg.r.ToString("X2") + bg.g.ToString("X2") + bg.b.ToString("X2")) + ").";
                // Only managed pixel operations run on the worker; Unity objects stay on the main thread.
                work.Task = Task.Run(() => {var scaled=ResizePixels(pixels,w,h,tw,th,mode,bg,job);if(scaled==null||job.Cancelled)return null;var encoded=EncodeManagedPng(scaled,tw,th,job);if(encoded!=null&&encoded.Length>NativeLimit(region)&&!job.Cancelled)encoded=EncodeManagedPng(scaled,tw,th,job,true);return encoded;});
                work.Task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex) { work.Error = work.Source + ": decode failed: " + ex.GetBaseException().Message; }
            finally { if (source != null) UnityEngine.Object.Destroy(source); }
            return work;
        }

        private void FinishImage(ImageWork work,int region)
        {
            try
            {
                byte[] encoded=work.Task.GetAwaiter().GetResult();
                if(encoded==null){work.Error="Resize cancelled.";return;}
                string reason;if(!ValidateNativePng(encoded,region,out reason)){work.Error=work.Source+": output PNG rejected: "+reason;return;}
                work.Png=encoded;
            }catch(Exception ex){work.Error=work.Source+": resize/encode failed: "+ex.GetBaseException().Message;}
        }

        private static int ClampIndex(int i, int length) { return Math.Max(0, Math.Min(length - 1, i)); }
        private static byte ToByte(float value) { return (byte)Math.Max(0, Math.Min(255, (int)(value + 0.5f))); }

        private static Color32[] ResizePixels(Color32[] source, int sw, int sh, int dw, int dh, string mode, Color32 bg, Job job)
        {
            var output = new Color32[dw * dh];
            double sx = (double)dw / sw, sy = (double)dh / sh;
            if (mode != "stretch") sx = sy = mode == "crop" ? Math.Max(sx, sy) : Math.Min(sx, sy);
            double left = (dw - sw * sx) * 0.5, bottom = (dh - sh * sy) * 0.5;
            // Pixel-center mapping keeps fit/crop centered and avoids a half-pixel shift.
            var x0 = new int[dw]; var x1 = new int[dw]; var fx = new float[dw]; var inside = new bool[dw];
            for (int x = 0; x < dw; x++)
            {
                double u = (x + 0.5 - left) / sx;
                inside[x] = u >= 0 && u < sw;
                double v = u - 0.5; int i = (int)Math.Floor(v);
                x0[x] = ClampIndex(i, sw); x1[x] = ClampIndex(i + 1, sw); fx[x] = (float)(v - i);
            }
            for (int y = 0; y < dh; y++)
            {
                if (job.Cancelled) return null;
                double u = (y + 0.5 - bottom) / sy;
                int row = y * dw;
                if (u < 0 || u >= sh)
                { for (int x = 0; x < dw; x++) output[row + x] = bg; continue; }
                double v = u - 0.5; int j = (int)Math.Floor(v);
                int r0 = ClampIndex(j, sh) * sw, r1 = ClampIndex(j + 1, sh) * sw;
                float fy = (float)(v - j);
                for (int x = 0; x < dw; x++)
                {
                    if (!inside[x]) { output[row + x] = bg; continue; }
                    Color32 a = source[r0 + x0[x]], b = source[r0 + x1[x]], c = source[r1 + x0[x]], d = source[r1 + x1[x]];
                    float f = fx[x];
                    // Interpolate premultiplied alpha to avoid dark/colored transparent-edge halos.
                    float wa = (1-f)*(1-fy)*a.a, wb = f*(1-fy)*b.a, wc = (1-f)*fy*c.a, wd = f*fy*d.a;
                    float alpha = wa + wb + wc + wd;
                    float red = wa*a.r + wb*b.r + wc*c.r + wd*d.r;
                    float green = wa*a.g + wb*b.g + wc*c.g + wd*d.g;
                    float blue = wa*a.b + wb*b.b + wc*c.b + wd*d.b;
                    if (bg.a == 255)
                    {
                        float remain = Math.Max(0f, 255f - alpha);
                        output[row+x] = new Color32(ToByte((red + remain*bg.r)/255f), ToByte((green + remain*bg.g)/255f), ToByte((blue + remain*bg.b)/255f), 255);
                    }
                    else if (alpha < 0.5f) output[row+x] = new Color32(0,0,0,0);
                    else output[row+x] = new Color32(ToByte(red/alpha), ToByte(green/alpha), ToByte(blue/alpha), ToByte(alpha));
                }
            }
            return output;
        }

        private static bool LooksLikePng(byte[] b)
        {
            return b != null && b.Length >= 8 && Read32(b, 0) == 0x89504e47 && Read32(b, 4) == 0x0d0a1a0a;
        }

        private bool ValidateNativePng(byte[] b, int region, out string reason)
        {
            reason = "Expected a static 8-bit RGB/RGBA PNG. Use a direct image URL, not an HTML share page or an unsupported format.";
            if (b == null || b.Length < 57) return false;
            if (b.Length > NativeLimit(region)) { reason = "Encoded PNG exceeds Rust's native byte limit of " + NativeLimit(region) + "."; return false; }
            if (!LooksLikePng(b)) return false;
            if (Read32(b, 8) != 13 || Read32(b, 12) != 0x49484452) return false;

            uint w = Read32(b, 16), h = Read32(b, 20);
            if (w == 0 || h == 0 || w > 2048 || h > 1024)
            {
                reason = "PNG dimensions exceed the configured limit.";
                return false;
            }

            if (b[24] != 8 || (b[25] != 2 && b[25] != 6) || b[26] != 0 || b[27] != 0 || b[28] != 0) return false;
            uint expectedWidth = region == 0 ? 512U : 2048U, expectedHeight = region == 0 ? 512U : 1024U;
            string warning = null;
            if (w != expectedWidth || h != expectedHeight)
            {
                warning = "Expected " + expectedWidth + "x" + expectedHeight + " for " + (region == 0 ? "head" : "body") + "; received " + w + "x" + h + ".";
                reason = warning; return false;
            }

            bool idat = false, endedIdat = false, palette = false;
            long imageBytes = 0;
            int offset = 8, chunks = 0;
            while (offset <= b.Length - 12)
            {
                if (++chunks > 8192) { reason = "Too many PNG chunks."; return false; }
                uint size = Read32(b, offset), type = Read32(b, offset + 4);
                if (size > (uint)(b.Length - offset - 12)) return false;
                for (int j = offset + 4; j < offset + 8; j++)
                    if (!((b[j] >= 65 && b[j] <= 90) || (b[j] >= 97 && b[j] <= 122))) return false;
                if ((b[offset + 6] & 32) != 0) return false;
                if (Crc(b, offset + 4, (int)size + 4) != Read32(b, offset + 8 + (int)size)) { reason = "PNG chunk CRC mismatch."; return false; }
                if (type == 0x6163544C || type == 0x6663544C || type == 0x66644154) { reason = "Animated PNG is not supported."; return false; }
                if (type == 0x49484452) { if (offset != 8 || size != 13) return false; }
                else if (type == 0x504c5445) { if (idat || palette || size == 0 || size > 768 || size % 3 != 0) return false; palette = true; }
                else if (type == 0x49444154) { if (endedIdat) return false; idat = true; imageBytes += size; }
                else if (type != 0x49454e44 && (b[offset + 4] & 32) == 0) return false;
                if (idat && type != 0x49444154) endedIdat = true;
                offset += (int)size + 12;
                if (type == 0x49454e44)
                {
                    if (size == 0 && idat && imageBytes > 0 && offset == b.Length)
                    {
                        if (!ImageProcessing.IsValidPNG(b, (int)expectedWidth, (int)expectedHeight))
                        {
                            reason = "Rust rejected this PNG.";
                            return false;
                        }
                        reason = warning;
                        return true;
                    }
                    return false;
                }
            }
            return false;
        }

        private static byte[] Existing(BasePlayer p, int region)
        {
            uint crc = region == 0 ? p.tattooHeadCrc : p.tattooBodyCrc;
            if (crc == 0) return Empty;
            byte[] data = FileStorage.server.Get(p.net.ID, region == 0 ? HeadPart : BodyPart, crc);
            if (data == null || data.Length == 0 || FileStorage.ComputeCrc(data) != crc)
                throw new InvalidOperationException("Existing tattoo texture missing or corrupt; no changes made.");
            return data;
        }

        private void Apply(BasePlayer p, byte[] head, byte[] body)
        {
            if (!Ready(p)) return;
            try
            {
                if (head == null) head = Existing(p, 0);
                if (body == null) body = Existing(p, 1);
                if ((head.Length != 0 && !ImageProcessing.IsValidPNG(head, 512, 512)) || (body.Length != 0 && !ImageProcessing.IsValidPNG(body, 2048, 1024)))
                {
                    SendReply(p, "Native PNG validation failed; no changes made.");
                    return;
                }

                uint expectedHead = head.Length == 0 ? 0U : FileStorage.ComputeCrc(head);
                uint expectedBody = body.Length == 0 ? 0U : FileStorage.ComputeCrc(body);
                if ((head.Length > 0 && expectedHead == 0) || (body.Length > 0 && expectedBody == 0))
                {
                    SendReply(p, "Invalid zero texture CRC; no changes made.");
                    return;
                }
                if (p.tattooHeadCrc == expectedHead && p.tattooBodyCrc == expectedBody)
                {
                    SendReply(p, "Tattoo already matches. No changes needed.");
                    return;
                }

                p.ApplyTattoo(p, head, body);
                if (p.tattooHeadCrc != expectedHead || p.tattooBodyCrc != expectedBody)
                {
                    PrintWarning("Native tattoo CRC verification failed for " + p.UserIDString);
                    SendReply(p, "Native result differs from requested textures. Inspect tattoos before retrying.");
                    return;
                }
                SendReply(p, "Tattoo applied. Head CRC: " + p.tattooHeadCrc + "; body CRC: " + p.tattooBodyCrc + ".");
            }
            catch (Exception ex)
            {
                PrintWarning("Native tattoo import failed for " + p.UserIDString + ": " + ex.GetBaseException().Message);
                SendReply(p, "Tattoo import failed: " + ex.GetBaseException().Message + " Check existing tattoos before retrying.");
            }
        }

        // Coordinates are top-left PNG pixels. No anatomical coordinates are guessed.
        public sealed class Region
        {
            public string Texture = "body";
            public string Side = "front";
            public int X, Y, Width, Height;
        }
        private const string EditorRoot = "TSA.Editor";
        private const string EditorCommand = "tsa.editor ";
        private readonly Dictionary<ulong, Editor> editors = new Dictionary<ulong, Editor>();
        private sealed class Editor
        {
            public BasePlayer Player, Target;
            public bool Remote;
            public ulong TargetId;
            public uint PreviewHead, PreviewBody;
            public bool PreviewSnapshot;
            public ulong Owner;
            public string Token = Guid.NewGuid().ToString("N");
            public string Side = "front", Name = "body", Url = "", Mode = "fit", Message = "Enter a direct image URL and press Enter, then Load.";
            public Region Area = new Region { Width = 2048, Height = 1024 };
            public int Page;
            public VisualMap Visual;
            public string Gender="male";
            public int VX=-1,VY=-1, VisualRevision;
            public int Scale = 100, Rotation = 0, Opacity = 100, X, Y;
            public bool FlipX,FlipY,ConfirmClose,ApplyQueued,StageIsClear,ConfirmDeleteDraft;
            public int Zoom=100,ZoomX,ZoomY,LayerSlot=-1,LayerRegion=-1;
            public uint LayerHead,LayerBody;
            public readonly List<PlacementLayer> Layers=new List<PlacementLayer>();
            public string SourceName="";
            public float LastProgress;
            public int UiZoom=-1,UiZoomX=-1,UiZoomY=-1;
            public bool Busy, Closed;
            public float Last, LastRender = -100f;
            public Color32[] Source;
            public int SW, SH;
            public Color32[] StagePixels;
            public bool StageClear;
            public bool HasStage { get { return StagePixels != null; } }
            public readonly List<HistoryEntry> Undo = new List<HistoryEntry>(), Redo = new List<HistoryEntry>();
            public bool HasUndo { get { return Undo.Count != 0; } }
            public uint BaseHead, BaseBody, HistoryHead, HistoryBody, PreviewCrc;
            public Color32[] CachedHead, CachedBody, WorkPixels;
            public uint CachedHeadCrc, CachedBodyCrc;
            public bool UiOpen, PendingRender, PendingClear;
            public VisualMap UiMap;
            public int UiRegion = -1;
            public uint UiCrc = uint.MaxValue;
            public string UiOutline = null;
            public int DebounceRevision;
            public Oxide.Plugins.Timer PreviewTimer;
            public string DragName;
            public int DragRevision;
            public bool OwnPreview;
            public NetworkableId PreviewEntity;
            public Coroutine Render;
            public Job RenderJob;
        }
        // Session layers are immutable snapshots; they remain separate until a
        // confirmed Apply flattens a single native texture. Source arrays are
        // shared read-only. Existing Rust tattoos are always the base layer.
        private sealed class PlacementLayer
        {
            public VisualMap Map;
            public Region Area;
            public string Gender,View,Mode,Name;
            public Color32[] Source;
            public int SW,SH,VX,VY,Scale,Rotation,Opacity,X,Y;
            public bool FlipX,FlipY,UsesVisual;
        }
        private static Region CopyRegion(Region r)
        {return new Region{Texture=r.Texture,Side=r.Side,X=r.X,Y=r.Y,Width=r.Width,Height=r.Height};}
        private bool ActivePlaced(Editor e)
        {return e.Source!=null&&ValidRegion(e.Area)&&(e.Visual==null||e.VX>=0&&e.VY>=0);}
        private bool CanRenderDesign(Editor e)
        {return ActivePlaced(e)||e.Layers.Count>0;}
        private bool HasUnsaved(Editor e)
        {return e.HasStage||e.Layers.Count>0||e.Source!=null||e.ApplyQueued;}
        private PlacementLayer SnapshotLayer(Editor e)
        {
            return new PlacementLayer{Map=e.Visual,UsesVisual=e.Visual!=null,Area=CopyRegion(e.Area),Gender=e.Gender,View=e.Side,Mode=e.Mode,
                Name=string.IsNullOrEmpty(e.SourceName)?"Tattoo":e.SourceName,Source=e.Source,SW=e.SW,SH=e.SH,
                VX=e.VX,VY=e.VY,Scale=e.Scale,Rotation=e.Rotation,Opacity=e.Opacity,X=e.X,Y=e.Y,FlipX=e.FlipX,FlipY=e.FlipY};
        }
        private PlacementLayer[] DesignLayers(Editor e)
        {
            var list=new List<PlacementLayer>(e.Layers);
            if(ActivePlaced(e))list.Insert(e.LayerSlot<0?list.Count:Math.Min(e.LayerSlot,list.Count),SnapshotLayer(e));
            return list.ToArray();
        }
        private long SourceBytes(Editor e,Color32[] except=null)
        {
            var seen=new HashSet<Color32[]>();long bytes=0;
            foreach(var layer in e.Layers)
                if(layer.Source!=null&&seen.Add(layer.Source))bytes+=(long)layer.Source.Length*4;
            if(e.Source!=null&&e.Source!=except&&seen.Add(e.Source))bytes+=(long)e.Source.Length*4;
            return bytes;
        }
        private bool DesignMatchesBase(Editor e)
        {
            var target=EditTarget(e);
            return e.LayerRegion<0||(target!=null&&target.tattooHeadCrc==e.LayerHead&&target.tattooBodyCrc==e.LayerBody);
        }
        private bool CanPickRegion(Editor e,int n)
        {
            if(e.LayerRegion<0||e.LayerRegion==n)return true;
            e.Message="Apply or discard the current "+(e.LayerRegion==0?"head":"body")+" layers before editing the other texture.";
            return false;
        }
        private void ResetActive(Editor e,bool keepSource=false)
        {
            if(!keepSource){e.Source=null;e.SW=e.SH=0;e.SourceName="";e.Url="";}
            e.VX=e.VY=-1;e.X=e.Y=e.Rotation=0;e.Scale=e.Opacity=100;e.FlipX=e.FlipY=false;e.LayerSlot=-1;
            e.UiOpen=false;
        }
        private void ResetDesign(Editor e,bool keepSource=false)
        {
            e.Layers.Clear();e.LayerRegion=-1;e.LayerHead=e.LayerBody=0;ResetActive(e,keepSource);
            Invalidate(e);ReleasePreview(e);
        }
        private bool KeepActiveLayer(Editor e)
        {
            if(e.StageIsClear){e.Message="Apply or discard the staged clear before keeping a layer.";return false;}
            if(!ActivePlaced(e)){e.Message="Load an image and select a placement first.";return false;}
            if(e.Layers.Count>=settings.MaxDraftLayers){e.Message="Layer limit reached. Apply or remove a layer.";return false;}
            int n=RegionIndex(e.Area);
            if(!CanPickRegion(e,n)||!DesignMatchesBase(e)){e.Message="Design base changed. Discard the design and start again.";return false;}
            if(e.LayerRegion<0){var target=EditTarget(e);e.LayerRegion=n;e.LayerHead=target.tattooHeadCrc;e.LayerBody=target.tattooBodyCrc;}
            e.Layers.Insert(e.LayerSlot<0?e.Layers.Count:Math.Min(e.LayerSlot,e.Layers.Count),SnapshotLayer(e));
            ResetActive(e);Invalidate(e);e.Message="Layer kept. Load another image or select a layer to edit.";
            return true;
        }
        private bool SelectLayer(BasePlayer p,Editor e,int index)
        {
            if(index<0||index>=e.Layers.Count)return false;
            if(e.Source!=null){e.Message="Keep or discard the active image before editing another layer.";return false;}
            var layer=e.Layers[index];e.Layers.RemoveAt(index);
            Invalidate(e);ReleasePreview(e);
            e.Visual=layer.Map;e.Gender=layer.Gender;e.Side=layer.View;e.Mode=layer.Mode;e.Area=CopyRegion(layer.Area);e.Name=e.Area.Texture;
            e.Source=layer.Source;e.SW=layer.SW;e.SH=layer.SH;e.SourceName=layer.Name;e.Url="";
            e.VX=layer.VX;e.VY=layer.VY;e.Scale=layer.Scale;e.Rotation=layer.Rotation;e.Opacity=layer.Opacity;e.X=layer.X;e.Y=layer.Y;
            e.FlipX=layer.FlipX;e.FlipY=layer.FlipY;e.LayerSlot=index;e.Zoom=100;e.UiOpen=false;
            e.Message="Editing layer "+(index+1)+". Keep Layer to return it to the stack.";
            return true;
        }
        private int CropWidth(Editor e){return e.Visual==null?VW:Math.Max(1,VW*100/e.Zoom);}
        private int CropHeight(Editor e){return e.Visual==null?VH:Math.Max(1,VH*100/e.Zoom);}
        private int CropLeft(Editor e){return Math.Max(0,Math.Min(VW-CropWidth(e),e.ZoomX-CropWidth(e)/2));}
        private int CropTop(Editor e){return Math.Max(0,Math.Min(VH-CropHeight(e),e.ZoomY-CropHeight(e)/2));}
        private static Color32[] CropPreview(Color32[] pixels,int left,int top,int width,int height)
        {
            if(left==0&&top==0&&width==VW&&height==VH)return pixels;
            // Pure display crop, retaining exact picking alignment. Never alter output UV pixels.
            var cropped=new Color32[width*height];
            for(int y=0;y<height;y++)
                Array.Copy(pixels,(VH-top-height+y)*VW+left,cropped,y*width,width);
            return cropped;
        }
        private void SetZoom(Editor e,int zoom)
        {
            if(e.Visual==null)return;
            if(e.StageIsClear){e.Message="Apply or discard the staged clear before changing zoom.";return;}
            e.Zoom=zoom;e.ZoomX=e.VX>=0?e.VX+e.X:VW/2;e.ZoomY=e.VY>=0?e.VY+e.Y:VH/2;
            Invalidate(e);ReleasePreview(e);e.UiOpen=false;
            e.Message=zoom==100?"Full body view.":"Zoomed on selected placement. Use 100% to return to full view.";
        }
        private sealed class DraftData
        {
            public uint Head,Body;
            public int Region;
            public PlacementLayer[] Layers;
        }
        private readonly object draftDiskLock=new object();
        private string DraftPath(ulong owner)
        {return Path.Combine(Oxide.Core.Interface.Oxide.DataDirectory,"TattooSignArtist","drafts",owner.ToString(CultureInfo.InvariantCulture)+".draft");}
        private static void WriteDraftLayer(BinaryWriter writer,PlacementLayer layer,Job cancel)
        {
            writer.Write(layer.UsesVisual);writer.Write(layer.Gender);writer.Write(layer.View);writer.Write(layer.Mode);writer.Write(layer.Name??"Tattoo");
            writer.Write(layer.Area.Texture);writer.Write(layer.Area.Side??"front");writer.Write(layer.Area.X);writer.Write(layer.Area.Y);writer.Write(layer.Area.Width);writer.Write(layer.Area.Height);
            writer.Write(layer.SW);writer.Write(layer.SH);writer.Write(layer.VX);writer.Write(layer.VY);writer.Write(layer.Scale);writer.Write(layer.Rotation);writer.Write(layer.Opacity);writer.Write(layer.X);writer.Write(layer.Y);writer.Write(layer.FlipX);writer.Write(layer.FlipY);
            var buffer=new byte[65536];
            for(int offset=0;offset<layer.Source.Length;)
            {
                if(cancel.Cancelled)throw new OperationCanceledException();
                int count=Math.Min(buffer.Length/4,layer.Source.Length-offset);
                for(int i=0;i<count;i++){var pixel=layer.Source[offset+i];int at=i*4;buffer[at]=pixel.r;buffer[at+1]=pixel.g;buffer[at+2]=pixel.b;buffer[at+3]=pixel.a;}
                writer.Write(buffer,0,count*4);offset+=count;
            }
        }
        private void SaveDraftFile(string path,DraftData draft,long budget,Job cancel)
        {
            long bytes=0;foreach(var layer in draft.Layers)bytes+=(long)layer.Source.Length*4;
            if(bytes>budget)throw new InvalidDataException("Draft exceeds the source memory budget.");
            lock(draftDiskLock)
            {
                if(cancel.Cancelled)throw new OperationCanceledException();
                string folder=Path.GetDirectoryName(path);Directory.CreateDirectory(folder);
                long total=0;
                foreach(string file in Directory.GetFiles(folder,"*.draft"))if(file!=path)total+=new FileInfo(file).Length;
                if(total+bytes+65536>512L*1048576)throw new IOException("Server draft storage quota reached.");
                AtomicWrite(path,stream=>{
                    using(var writer=new BinaryWriter(stream,System.Text.Encoding.UTF8,true))
                    {
                        writer.Write(0x54534138);writer.Write(1);writer.Write(draft.Head);writer.Write(draft.Body);writer.Write(draft.Region);writer.Write(draft.Layers.Length);
                        foreach(var layer in draft.Layers)WriteDraftLayer(writer,layer,cancel);
                        if(cancel.Cancelled)throw new OperationCanceledException();
                    }
                });
            }
        }
        private DraftData ReadDraftFile(string path,long budget,int maxLayers,Job cancel)
        {
            lock(draftDiskLock)
            using(var stream=File.OpenRead(path))
            using(var reader=new BinaryReader(stream))
            {
                if(stream.Length>budget+65536||reader.ReadInt32()!=0x54534138||reader.ReadInt32()!=1)throw new InvalidDataException("Unsupported or oversized draft.");
                var draft=new DraftData{Head=reader.ReadUInt32(),Body=reader.ReadUInt32(),Region=reader.ReadInt32()};
                int count=reader.ReadInt32();
                if(count<1||count>maxLayers||(draft.Region!=0&&draft.Region!=1))throw new InvalidDataException("Invalid draft layer count or region.");
                draft.Layers=new PlacementLayer[count];long remaining=budget;
                for(int k=0;k<count;k++)
                {
                    if(cancel.Cancelled)throw new OperationCanceledException();
                    var layer=new PlacementLayer{UsesVisual=reader.ReadBoolean(),Gender=reader.ReadString(),View=reader.ReadString(),Mode=reader.ReadString(),Name=reader.ReadString()};
                    layer.Area=new Region{Texture=reader.ReadString(),Side=reader.ReadString(),X=reader.ReadInt32(),Y=reader.ReadInt32(),Width=reader.ReadInt32(),Height=reader.ReadInt32()};
                    layer.SW=reader.ReadInt32();layer.SH=reader.ReadInt32();layer.VX=reader.ReadInt32();layer.VY=reader.ReadInt32();
                    layer.Scale=reader.ReadInt32();layer.Rotation=reader.ReadInt32();layer.Opacity=reader.ReadInt32();layer.X=reader.ReadInt32();layer.Y=reader.ReadInt32();layer.FlipX=reader.ReadBoolean();layer.FlipY=reader.ReadBoolean();
                    string parsed;
                    if(!ValidRegion(layer.Area)||RegionIndex(layer.Area)!=draft.Region||!TryMode(layer.Mode,out parsed)||
                        (layer.Gender!="male"&&layer.Gender!="female")||(layer.View!="front"&&layer.View!="back"&&layer.View!="side-a"&&layer.View!="side-b")||
                        layer.Name.Length>80||layer.SW<1||layer.SH<1||layer.SW>8192||layer.SH>8192||(long)layer.SW*layer.SH>4194304||
                        layer.Scale<1||layer.Scale>500||layer.Rotation<0||layer.Rotation>=360||layer.Opacity<0||layer.Opacity>100)
                        throw new InvalidDataException("Invalid draft layer.");
                    if(layer.UsesVisual&&(layer.VX<0||layer.VX>=VW||layer.VY<0||layer.VY>=VH||
                        (long)layer.VX+layer.X<0||(long)layer.VX+layer.X>=VW||(long)layer.VY+layer.Y<0||(long)layer.VY+layer.Y>=VH))
                        throw new InvalidDataException("Invalid visual placement.");
                    if(!layer.UsesVisual&&(Math.Abs((long)layer.X)>layer.Area.Width||Math.Abs((long)layer.Y)>layer.Area.Height))
                        throw new InvalidDataException("Invalid UV offset.");
                    long length=(long)layer.SW*layer.SH*4;
                    if(length>remaining||length>stream.Length-stream.Position)throw new InvalidDataException("Draft source budget exceeded.");
                    remaining-=length;layer.Source=new Color32[layer.SW*layer.SH];
                    for(int offset=0;offset<layer.Source.Length;)
                    {
                        if(cancel.Cancelled)throw new OperationCanceledException();
                        int amount=Math.Min(16384,layer.Source.Length-offset);byte[] raw=reader.ReadBytes(amount*4);
                        if(raw.Length!=amount*4)throw new EndOfStreamException();
                        for(int i=0;i<amount;i++){int at=i*4;layer.Source[offset+i]=new Color32(raw[at],raw[at+1],raw[at+2],raw[at+3]);}
                        offset+=amount;
                    }
                    draft.Layers[k]=layer;
                }
                if(stream.Position!=stream.Length)throw new InvalidDataException("Unexpected draft bytes.");
                return draft;
            }
        }
        private void StartDraftOperation(BasePlayer p,Editor e,string operation)
        {
            if(e.Remote||operation!="save"&&operation!="load"&&operation!="delete")return;
            if(operation=="delete"&&!e.ConfirmDeleteDraft){e.ConfirmDeleteDraft=true;e.Message="Press Confirm to delete the saved draft. Current design is unaffected.";DrawEditor(p,e);return;}
            e.ConfirmDeleteDraft=false;
            if(e.Busy||e.RenderJob!=null||e.PendingRender||e.PreviewTimer!=null||Volatile.Read(ref workerCount)>=workerLimit)
            {e.Message="Wait for current processing before accessing drafts.";DrawEditor(p,e);return;}
            if(operation=="load"&&(HasUnsaved(e)||e.Source!=null))
            {e.Message="Discard or apply the current design before loading a draft.";DrawEditor(p,e);return;}
            DraftData draft=null;
            if(operation=="save")
            {
                if(!CanRenderDesign(e)||e.StageIsClear||!DesignMatchesBase(e))
                {e.Message="Place an image on an unchanged base before saving a draft.";DrawEditor(p,e);return;}
                var layers=DesignLayers(e);
                if(layers.Length>settings.MaxDraftLayers){e.Message="Too many layers for a draft.";DrawEditor(p,e);return;}
                var target=EditTarget(e);draft=new DraftData{Head=target.tattooHeadCrc,Body=target.tattooBodyCrc,Region=RegionIndex(e.Area),Layers=layers};
            }
            e.Busy=true;e.RenderJob=new Job();e.Message=operation=="save"?"Saving draft...":operation=="delete"?"Deleting draft...":"Loading draft...";DrawEditor(p,e);
            try{e.Render=ServerMgr.Instance.StartCoroutine(DraftRoutine(p,e,operation,draft,e.RenderJob));}
            catch(Exception ex){e.Busy=false;e.RenderJob=null;e.Message="Draft operation failed: "+ex.Message;DrawEditor(p,e);}
        }
        private IEnumerator DraftRoutine(BasePlayer p,Editor e,string operation,DraftData draft,Job cancel)
        {
            try
            {
                string path=DraftPath(e.Owner);long budget=settings.MaxEditorSourceMiB*1048576L;int maxLayers=settings.MaxDraftLayers;
                Interlocked.Increment(ref workerCount);
                var work=Task.Run(()=>{
                    try
                    {
                        if(operation=="save"){SaveDraftFile(path,draft,budget,cancel);return draft;}
                        if(operation=="delete"){lock(draftDiskLock){if(cancel.Cancelled)throw new OperationCanceledException();if(File.Exists(path))File.Delete(path);}return (DraftData)null;}
                        if(!File.Exists(path))throw new InvalidDataException("No saved draft found.");
                        return ReadDraftFile(path,budget,maxLayers,cancel);
                    }
                    finally{Interlocked.Decrement(ref workerCount);}
                });
                work.ContinueWith(t=>{var ignored=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
                while(!work.IsCompleted){if(e.Closed||!EditorAllowed(p,e))cancel.Cancelled=true;yield return null;}
                if(cancel.Cancelled||e.Closed||!EditorAllowed(p,e))yield break;
                try
                {
                    var loaded=work.GetAwaiter().GetResult();
                    if(operation=="save")e.Message="Draft saved locally. It can be reopened after disconnect or restart.";
                    else if(operation=="delete")e.Message="Saved draft deleted. Current design unchanged.";
                    else
                    {
                    var target=EditTarget(e);
                    if(target.tattooHeadCrc!=loaded.Head||target.tattooBodyCrc!=loaded.Body)
                        throw new InvalidDataException("Saved tattoos changed since the draft. It was not loaded.");
                    foreach(var layer in loaded.Layers)
                    {
                        if(!layer.UsesVisual)continue;
                        layer.Map=GetVisualMap(layer.Gender,layer.View);
                        int pick=layer.Map.Pick[layer.VY*VW+layer.VX];
                        if(pick<0||(pick<VHead)!=(loaded.Region==0))throw new InvalidDataException("Draft model mapping changed.");
                    }
                    ResetDesign(e);e.Layers.AddRange(loaded.Layers);e.LayerRegion=loaded.Region;e.LayerHead=loaded.Head;e.LayerBody=loaded.Body;
                    var first=loaded.Layers[0];e.Visual=first.Map;e.Gender=first.Gender;e.Side=first.View;e.Name=first.Area.Texture;e.Area=CopyRegion(first.Area);e.Zoom=100;e.UiOpen=false;
                    e.Message="Draft loaded. Select a layer to edit or Apply after preview.";
                    }
                }
                catch(Exception ex){e.Message="Draft operation failed: "+ex.GetBaseException().Message;}
            }
            finally
            {
                e.Busy=false;e.Render=null;e.RenderJob=null;
                if(!e.Closed&&EditorAllowed(p,e)){DrawEditor(p,e);if(operation=="load")ScheduleVisualPreview(p,e);}
            }
        }
        private int WidthFor(int region) { return region == 0 ? 512 : 2048; }
        private int HeightFor(int region) { return region == 0 ? 512 : 1024; }
        private static int RegionIndex(Region r) { return r.Texture == "head" ? 0 : 1; }
        private bool ValidRegion(Region r)
        {
            if (r == null || (r.Texture != "body" && r.Texture != "head") || (r.Side != "front" && r.Side != "back")) return false;
            int n = RegionIndex(r);
            return r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 && (long)r.X+r.Width <= WidthFor(n) && (long)r.Y+r.Height <= HeightFor(n);
        }
        private static bool SafeName(string n)
        {
            if (string.IsNullOrEmpty(n) || n.Length > 24) return false;
            foreach (char c in n) if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '-') return false;
            return n != "head" && n != "body";
        }
        private void ConfigureRegion(BasePlayer p, string[] a)
        {
            if (!Allowed(p)) return;
            if (settings.Regions == null) settings.Regions = new Dictionary<string, Region>();
            if (a.Length == 2 && a[1] == "list")
            {
                string msg = "Calibrated UV regions (top-left pixels):";
                foreach (var pair in settings.Regions) if (ValidRegion(pair.Value)) { var r = pair.Value; msg += "\n" + pair.Key + " " + r.Texture + " " + r.Side + " " + r.X + " " + r.Y + " " + r.Width + " " + r.Height; }
                SendReply(p, msg); return;
            }
            if (!CanModerate(p)) { SendReply(p, "Changing shared UV regions requires "+AdminPerm+"."); return; }
            if (a.Length == 3 && a[1] == "remove" && SafeName(a[2])) { settings.Regions.Remove(a[2]); Config.WriteObject(settings,true); SendReply(p,"Region removed."); return; }
            int x,y,w,h;
            if (a.Length != 9 || a[1] != "set" || !SafeName(a[2]) || !int.TryParse(a[5],out x) || !int.TryParse(a[6],out y) || !int.TryParse(a[7],out w) || !int.TryParse(a[8],out h))
            { SendReply(p,"/tsil region set <name> <head|body> <front|back> <x> <y> <width> <height>\n/tsil region list | /tsil region remove <name>"); return; }
            var area = new Region { Texture=a[3], Side=a[4], X=x,Y=y,Width=w,Height=h };
            if (!ValidRegion(area)) { SendReply(p,"Region outside native texture bounds."); return; }
            if (settings.Regions.Count >= 40 && !settings.Regions.ContainsKey(a[2])) { SendReply(p,"Maximum 40 regions."); return; }
            settings.Regions[a[2]] = area; Config.WriteObject(settings,true); SendReply(p,"Calibrated region saved: " + a[2] + ". Reopen editor to select it.");
        }
        // The owner is the CUI recipient; the target owns the tattoo textures.
        // Never infer the target from a client-supplied UI command.
        private bool RemoteLocked(ulong id,Editor except=null)
        {
            foreach(var e in editors.Values)
                if(e!=except&&!e.Closed&&e.Remote&&e.TargetId==id)return true;
            return false;
        }
        private BasePlayer EditTarget(Editor e){return e.Remote?e.Target:e.Player;}
        private bool EditorAllowed(BasePlayer owner,Editor e)
        {
            if(owner==null||e==null||e.Closed||e.Player!=owner||e.Owner!=owner.userID)return false;
            Editor current;
            if(!editors.TryGetValue(e.Owner,out current)||current!=e)return false;
            if(!e.Remote)return Allowed(owner);
            return CanModerate(owner)&&TargetReady(e.Target)&&e.Target.userID==e.TargetId&&!RemoteLocked(e.TargetId,e);
        }
        private bool EditorReady(BasePlayer owner,Editor e)
        {
            if(!EditorAllowed(owner,e))return false;
            if(!e.Remote)return Ready(owner);
            if(jobs.ContainsKey(e.TargetId)){e.Message="Target import is active.";return false;}
            return true;
        }
        private void CloseTargetEditors(BasePlayer target,Editor keep=null)
        {
            if(target==null)return;
            foreach(var e in new List<Editor>(editors.Values))
            {
                if(e==keep||e.Closed)continue;
                if(e.Owner==target.userID||(e.Remote&&e.TargetId==target.userID))CloseEditorSession(e);
            }
        }
        private void OpenRemoteEditor(BasePlayer actor,BasePlayer target)
        {
            if(!CanModerate(actor)||actor==null)return;
            if(NativeBusy(actor.userID)){AdminReply(actor,"Finish or discard your native session first.");return;}
            if(!TargetReady(target)){AdminReply(actor,"Target must be alive, spawned and outside the native tattoo editor.");return;}
            if(RemoteLocked(target.userID)){AdminReply(actor,"Target already has a moderator editing session. Close it or use admin cancel.");return;}
            if(jobs.ContainsKey(actor.userID)||jobs.ContainsKey(target.userID)){AdminReply(actor,"An import is active. Cancel it or retry after completion.");return;}
            int count=editors.Count;
            if(editors.ContainsKey(actor.userID))count--;
            if(target.userID!=actor.userID&&editors.ContainsKey(target.userID))count--;
            if(count>=settings.MaxOpenEditors){AdminReply(actor,"Editor limit reached.");return;}
            CloseEditor(actor);CloseTargetEditors(target);CloseModeration(actor);
            var e=new Editor{Player=actor,Owner=actor.userID,Target=target,TargetId=target.userID,Remote=true,
                Last=Time.realtimeSinceStartup,Mode=settings.ResizeMode};
            editors[actor.userID]=e;
            SetVisual(actor,e,"male","front");DrawEditor(actor,e);
        }
        private void OpenEditor(BasePlayer p)
        {
            Editor e;
            if(editors.TryGetValue(p.userID,out e)&&e.Remote)CloseEditor(p);
            if (!Ready(p)) return;
            CloseModeration(p);
            if (editors.TryGetValue(p.userID,out e)) { e.Last=Time.realtimeSinceStartup; e.UiOpen=false; DrawEditor(p,e); return; }
            if (editors.Count >= settings.MaxOpenEditors || jobs.ContainsKey(p.userID)) { SendReply(p,"Editor limit reached or import already active."); return; }
            e = new Editor { Player=p, Owner=p.userID, Last=Time.realtimeSinceStartup, Mode=settings.ResizeMode };
            editors[p.userID]=e; SetVisual(p,e,"male","front"); DrawEditor(p,e);
        }
        private void ReleasePreview(Editor e)
        {
            if (e.OwnPreview && e.PreviewCrc != 0 && FileStorage.server != null)
            {
                // A CRC slot may be shared with another open editor. Transfer ownership if necessary.
                Editor other = null;
                foreach (var a in editors.Values) if (a != e && a.PreviewCrc == e.PreviewCrc && a.PreviewEntity.Equals(e.PreviewEntity)) { other=a; break; }
                if (other != null) other.OwnPreview=true;
                else try { if (FileStorage.server.GetCrc(e.PreviewEntity,(ulong)e.PreviewCrc)==e.PreviewCrc) FileStorage.server.Remove(e.PreviewEntity,(ulong)e.PreviewCrc); } catch (Exception ex) { PrintWarning("Preview cleanup: " + ex.Message); }
            }
            e.PreviewCrc=0; e.OwnPreview=false; e.PreviewSnapshot=false;
        }
        private void Invalidate(Editor e)
        {
            e.VisualRevision++; e.DebounceRevision++; e.StagePixels=null; e.StageClear=false;e.StageIsClear=false; e.PendingRender=false;e.ApplyQueued=false;e.ConfirmClose=false;
            if(e.PreviewTimer!=null){e.PreviewTimer.Destroy();e.PreviewTimer=null;}
            if(e.RenderJob!=null&&!e.Busy)e.RenderJob.Cancelled=true;
        }
        private void CloseEditor(BasePlayer p)
        {
            Editor e;
            if (!editors.TryGetValue(p.userID,out e)) return;
            CloseEditorSession(e);
        }
        private void CloseEditorSession(Editor e)
        {
            if(e.Closed)return;
            e.Closed=true;
            if(e.PreviewTimer!=null){e.PreviewTimer.Destroy();e.PreviewTimer=null;}
            if(e.RenderJob!=null)e.RenderJob.Cancelled=true;
            if(e.RenderJob!=null&&e.Render!=null&&ServerMgr.Instance!=null)ServerMgr.Instance.StopCoroutine(e.Render);
            Job j;if(jobs.TryGetValue(e.Owner,out j)&&j.Editor==e)Cancel(j);
            if(e.Player!=null&&e.Player.IsConnected)CuiHelper.DestroyUi(e.Player,EditorRoot);
            ReleasePreview(e);editors.Remove(e.Owner);
        }
        private void PruneEditors()
        {
            foreach (var mod in new List<ModerationUi>(moderationUi.Values)) if (mod.Player == null || !CanModerate(mod.Player) || !mod.Player.IsConnected || Time.realtimeSinceStartup-mod.Last>600f) { if(mod.Player!=null)CloseModeration(mod.Player); else moderationUi.Remove(mod.Owner); }
            foreach (var e in new List<Editor>(editors.Values))
                if (!EditorAllowed(e.Player,e) || Time.realtimeSinceStartup-e.Last>settings.EditorIdleMinutes*60f) CloseEditorSession(e);
        }
        private static string F(float n) { return n.ToString("0.####",CultureInfo.InvariantCulture); }
        private static string A(float x,float y) { return F(x)+" "+F(y); }
        private static string Cmd(Editor e,string cmd) { return EditorCommand+e.Token+" "+cmd; }
        private void Label(CuiElementContainer c,string t,float x,float y,float w,float h,int size=14,TextAnchor align=TextAnchor.MiddleLeft,string color="0.87 0.91 0.95 1")
        { c.Add(new CuiLabel { Text={Text=t,FontSize=size,Align=align,Color=color},RectTransform={AnchorMin=A(x,y),AnchorMax=A(x+w,y+h)} },"TSA.Controls.Content"); }
        private void Btn(CuiElementContainer c,Editor e,string text,string cmd,float x,float y,float w,float h,bool active=false)
        { c.Add(new CuiButton { Button={Color=active?"0.16 0.43 0.46 1":"0.20 0.25 0.30 1",Command=Cmd(e,cmd)},Text={Text=text,FontSize=13,Align=TextAnchor.MiddleCenter,Color="0.95 0.97 1 1"},RectTransform={AnchorMin=A(x,y),AnchorMax=A(x+w,y+h)} },"TSA.Controls.Content"); }
                // Mesh-derived, orthographic projection maps generated from the supplied client meshes.
        private const int VW=320,VH=512,VHead=512*512,VBody=2048*1024;
        private const int PickStep=10;
        private sealed class HitCell { public int X,Y,X1,Y1,Pick; }
        private sealed class VisualMap
        {
            public int[] Pick, Offsets, Atlas;
            public Color32[] Base;
            public byte[] BasePng;
            public List<HitCell> Hits;
            public long LastUse;
            public long Bytes { get { return 4L*(Pick.Length+Offsets.Length+Atlas.Length+Base.Length)+Hits.Count*64L+BasePng.Length; } }
        }
        private sealed class HistoryEntry { public int Region; public byte[] Data; }
        private readonly Dictionary<string,VisualMap> modelCache=new Dictionary<string,VisualMap>();
        private long useClock,cacheHits,cacheMisses,uiBytes,uiMessages,renderCount,candidateCount,renderTicks,mainDecodeTicks,encodeTicks;
        private int workerCount,workerLimit,debounceMs,historyLimit,cacheMiB;
        private Color32[] blankHead,blankBody;
        private long historyBudget;
        private void ConfigurePerformance()
        {
            string profile=(settings.PerformanceProfile??"balanced").ToLowerInvariant();
            if(profile!="performance"&&profile!="quality")profile="balanced";
            settings.PerformanceProfile=profile;
            bool fast=profile=="performance",quality=profile=="quality";
            debounceMs=settings.PreviewDebounceMs<=0?(fast?500:quality?150:250):Math.Max(100,Math.Min(2000,settings.PreviewDebounceMs));
            workerLimit=settings.MaxRenderWorkers<=0?(fast?1:2):Math.Max(1,Math.Min(4,settings.MaxRenderWorkers));
            cacheMiB=settings.ModelCacheMiB<=0?(fast?32:quality?128:64):Math.Max(8,Math.Min(256,settings.ModelCacheMiB));
            historyLimit=settings.UndoHistory<=0?(fast?3:quality?10:5):Math.Max(1,Math.Min(20,settings.UndoHistory));
            historyBudget=(fast?16L:quality?64L:32L)*1048576;
        }
        private long CacheBytes(){long n=0;foreach(var m in modelCache.Values)n+=m.Bytes;return n;}
        private void TrimCache()
        {
            while(CacheBytes()>cacheMiB*1048576L&&modelCache.Count>0)
            {
                string key=null;long oldest=long.MaxValue;
                foreach(var pair in modelCache)if(pair.Value.LastUse<oldest){key=pair.Key;oldest=pair.Value.LastUse;}
                modelCache.Remove(key); // Editors and active workers retain their immutable map reference.
            }
        }
        private VisualMap GetVisualMap(string gender,string view)
        {
            string key=gender+"-"+view;VisualMap map;
            if(modelCache.TryGetValue(key,out map))cacheHits++;
            else
            {
                // A view evicted from the LRU may still be owned by another open editor.
                foreach(var e in editors.Values)if(e.Visual!=null&&e.Gender==gender&&e.Side==view){map=e.Visual;break;}
                if(map==null){cacheMisses++;map=ReadVisualMap(gender,view);}else cacheHits++;
                modelCache[key]=map;
            }
            map.LastUse=++useClock;TrimCache();return map;
        }
        private static void BuildIndex(VisualMap map,int[] project)
        {
            int n=VW*VH;map.Offsets=new int[n+1];
            for(int i=0;i<project.Length;i++)
            {
                int screen=project[i];if(screen<0)continue;int pick=map.Pick[screen];
                if(pick>=0&&(pick<VHead)==(i<VHead))map.Offsets[screen+1]++;
            }
            for(int i=1;i<=n;i++)map.Offsets[i]+=map.Offsets[i-1];
            map.Atlas=new int[map.Offsets[n]];var cursor=(int[])map.Offsets.Clone();
            for(int i=0;i<project.Length;i++)
            {
                int screen=project[i];if(screen<0)continue;int pick=map.Pick[screen];
                if(pick>=0&&(pick<VHead)==(i<VHead))map.Atlas[cursor[screen]++]=i;
            }
            map.Hits=new List<HitCell>();
            for(int y=0;y<VH;y+=PickStep)for(int x=0;x<VW;x+=PickStep)
            {
                int x1=Math.Min(VW,x+PickStep),y1=Math.Min(VH,y+PickStep),best=-1;double dist=double.MaxValue;
                double cx=(x+x1)*.5,cy=(y+y1)*.5;
                for(int yy=y;yy<y1;yy++)for(int xx=x;xx<x1;xx++)if(map.Pick[yy*VW+xx]>=0){double d=(xx+.5-cx)*(xx+.5-cx)+(yy+.5-cy)*(yy+.5-cy);if(d<dist){dist=d;best=yy*VW+xx;}}
                if(best>=0)map.Hits.Add(new HitCell{X=x,Y=y,X1=x1,Y1=y1,Pick=best});
            }
        }
        private void PerformanceCommand(BasePlayer p,string[] args)
        {
            if(!args[0].Equals("benchmark",StringComparison.OrdinalIgnoreCase)&&!CanModerate(p)){SendReply(p,"Server performance diagnostics and cache management require "+AdminPerm+".");return;}
            if(args[0].Equals("cache",StringComparison.OrdinalIgnoreCase)&&args.Length==2&&args[1].Equals("clear",StringComparison.OrdinalIgnoreCase)){modelCache.Clear();SendReply(p,"Cache cleared; open editors retain their maps until closed.");return;}
            if(args[0].Equals("benchmark",StringComparison.OrdinalIgnoreCase))
            {
                Editor ed;if(!editors.TryGetValue(p.userID,out ed)||ed.Visual==null||ed.VX<0){SendReply(p,"Open the visual editor and select a position first. Benchmark reports actual indexed candidate counts, not simulated FPS.");return;}
                double half=36.0*ed.Scale/100*(Math.Abs(Math.Cos(ed.Rotation*Math.PI/180))+Math.Abs(Math.Sin(ed.Rotation*Math.PI/180)));
                int x0=Math.Max(0,(int)Math.Floor(ed.VX+ed.X-half)),x1=Math.Min(VW-1,(int)Math.Ceiling(ed.VX+ed.X+half));
                int y0=Math.Max(0,(int)Math.Floor(ed.VY+ed.Y-half)),y1=Math.Min(VH-1,(int)Math.Ceiling(ed.VY+ed.Y+half));
                long count=0;for(int y=y0;y<=y1;y++)if(x1>=x0)count+=ed.Visual.Offsets[y*VW+x1+1]-ed.Visual.Offsets[y*VW+x0];
                SendReply(p,"Conservative candidate bound: "+count+"; old full scan: "+(RegionIndex(ed.Area)==0?VHead:VBody)+" atlas pixels. Bound includes both regions; rotation further clips it.");return;
            }
            long renders=Interlocked.Read(ref renderCount),ticks=Interlocked.Read(ref renderTicks);
            SendReply(p,"Profile: "+settings.PerformanceProfile+"; preview debounce: "+debounceMs+" ms; workers: "+Volatile.Read(ref workerCount)+"/"+workerLimit+"; cached maps: "+modelCache.Count+" ("+(CacheBytes()/1048576.0).ToString("0.0",CultureInfo.InvariantCulture)+" MiB / "+cacheMiB+" MiB); hits/misses: "+cacheHits+"/"+cacheMisses+"; editors: "+editors.Count+"; completed renders: "+renders+"; mean worker ms: "+(renders==0?0:ticks*1000.0/Stopwatch.Frequency/renders).ToString("0.00",CultureInfo.InvariantCulture)+"; candidate pixels: "+Interlocked.Read(ref candidateCount)+"; decode ms total: "+(mainDecodeTicks*1000.0/Stopwatch.Frequency).ToString("0.0",CultureInfo.InvariantCulture)+"; export ms total: "+(Interlocked.Read(ref encodeTicks)*1000.0/Stopwatch.Frequency).ToString("0.0",CultureInfo.InvariantCulture)+"; CUI payload: "+uiBytes+" bytes / "+uiMessages+" updates (excludes image transfers).");
        }
        private VisualMap ReadVisualMap(string gender,string view)
        {
            string folder=Path.Combine(Oxide.Core.Interface.Oxide.DataDirectory,"TattooSignArtist");
            string stem=Path.Combine(folder,gender+"-"+view);
            var map=new VisualMap();
            using(var file=File.OpenRead(stem+".map.gz"))
            using(var zip=new System.IO.Compression.GZipStream(file,System.IO.Compression.CompressionMode.Decompress))
            using(var r=new BinaryReader(zip))
            {
                if(r.ReadInt32()!=0x54534135||r.ReadInt32()!=VW||r.ReadInt32()!=VH||r.ReadInt32()!=VHead+VBody)throw new Exception("Invalid visual map header.");
                map.Pick=ReadMapInts(r,VW*VH);var project=ReadMapInts(r,VHead+VBody);
                if(zip.ReadByte()!=-1)throw new Exception("Unexpected visual map data.");
                foreach(int at in map.Pick)if(at < -1 || at>=VHead+VBody)throw new Exception("Invalid pick index.");
                foreach(int at in project)if(at < -1 || at>=VW*VH)throw new Exception("Invalid projection index.");
                BuildIndex(map,project);
            }
            Texture2D t=null;
            try{t=new Texture2D(2,2,TextureFormat.RGBA32,false);if(!t.LoadImage(map.BasePng=File.ReadAllBytes(stem+".png"),false)||t.width!=VW||t.height!=VH)throw new Exception("Invalid mannequin PNG.");map.Base=t.GetPixels32();}
            finally{if(t!=null)UnityEngine.Object.Destroy(t);}
            return map;
        }
        private static int[] ReadMapInts(BinaryReader r,int count)
        {
            byte[] b=r.ReadBytes(count*4);if(b.Length!=count*4)throw new EndOfStreamException();int[] a=new int[count];
            if(BitConverter.IsLittleEndian)Buffer.BlockCopy(b,0,a,0,b.Length);else for(int i=0;i<count;i++)a[i]=b[i*4]|b[i*4+1]<<8|b[i*4+2]<<16|b[i*4+3]<<24;return a;
        }
        private void SetVisual(BasePlayer p,Editor e,string gender,string view)
        {
            try
            {
                var map=GetVisualMap(gender,view);Invalidate(e);ReleasePreview(e);e.Visual=map;e.Gender=gender;e.Side=view;e.VX=e.VY=-1;e.X=e.Y=0;e.Zoom=100;e.UiOpen=false;int n=e.LayerRegion<0?1:e.LayerRegion;e.Name=n==0?"head":"body";e.Area=new Region{Texture=e.Name,Width=WidthFor(n),Height=HeightFor(n)};e.Message="Click a location on the body, then load an image or press Preview.";
            }
            catch(Exception ex){e.Message="Visual assets unavailable: "+ex.Message+". Use UV editor or install the data folder.";}
        }
        private static Color32[] MakeBodyPreview(VisualMap map,Color32[] head,Color32[] body)
        {
            var result=(Color32[])map.Base.Clone();
            for(int i=0;i<map.Pick.Length;i++)
            {
                int at=map.Pick[i];if(at<0)continue;Color32 p=at<VHead?head[at]:body[at-VHead];if(p.a==0)continue;
                int dst=(VH-1-i/VW)*VW+i%VW;Color32 b=result[dst];float a=p.a/255f;float shade=b.r/255f;
                result[dst]=new Color32(ToByte(b.r*(1-a)+p.r*a*shade),ToByte(b.g*(1-a)+p.g*a*shade),ToByte(b.b*(1-a)+p.b*a*shade),255);
            }return result;
        }
        private void StoreEditorPreview(Editor e,byte[] bytes)
        {
            if(CommunityEntity.ServerInstance==null||CommunityEntity.ServerInstance.net==null)throw new Exception("CUI image storage unavailable.");
            var id=CommunityEntity.ServerInstance.net.ID;uint crc=FileStorage.ComputeCrc(bytes);if(crc==0)throw new Exception("Invalid preview CRC.");
            uint existing=FileStorage.server.GetCrc(id,(ulong)crc);if(existing!=0&&existing!=crc)throw new Exception("Preview storage slot collision.");
            if(existing==0){FileStorage.server.StoreByCrc(id,FileStorage.Type.png,bytes);e.OwnPreview=true;}
            e.PreviewEntity=id;e.PreviewCrc=crc;
        }
        private void EnsureBodyPreview(BasePlayer p,Editor e)
        {
            if(e.Visual==null||e.PreviewCrc!=0)return;
            var target=EditTarget(e);
            try{
                if(target.tattooHeadCrc==0&&target.tattooBodyCrc==0&&e.Zoom==100)StoreEditorPreview(e,e.Visual.BasePng);
                else {var image=target.tattooHeadCrc==0&&target.tattooBodyCrc==0?e.Visual.Base:MakeBodyPreview(e.Visual,GetCachedExisting(target,e,0),GetCachedExisting(target,e,1));int w=CropWidth(e),h=CropHeight(e);StoreEditorPreview(e,EncodePixels(CropPreview(image,CropLeft(e),CropTop(e),w,h),w,h));}
                e.PreviewHead=target.tattooHeadCrc;e.PreviewBody=target.tattooBodyCrc;e.PreviewSnapshot=true;
            }
            catch(Exception ex){e.Message="Body preview failed: "+ex.Message;}
        }
        private void DrawBodyPicker(CuiElementContainer c,Editor e)
        {
            if(e.Zoom==100)
            {
                foreach(var hit in e.Visual.Hits)
                    c.Add(new CuiButton{Button={Color="0 0 0 0",Command=Cmd(e,"pick "+hit.Pick)},Text={Text="",FontSize=1},RectTransform={AnchorMin=A((float)hit.X/VW,1f-(float)hit.Y1/VH),AnchorMax=A((float)hit.X1/VW,1f-(float)hit.Y/VH)}},"TSA.Picker");
                return;
            }
            int left=CropLeft(e),top=CropTop(e),w=CropWidth(e),h=CropHeight(e);
            // Finer hit targets at higher zoom; map indices are still native 320x512.
            int step=e.Zoom>=200?Math.Max(2,PickStep*100/e.Zoom):PickStep;
            for(int y=top;y<top+h;y+=step)for(int x=left;x<left+w;x+=step)
            {
                int x1=Math.Min(x+step,left+w),y1=Math.Min(y+step,top+h),best=-1;double distance=double.MaxValue;
                double cx=(x+x1)*.5,cy=(y+y1)*.5;
                for(int yy=y;yy<y1;yy++)for(int xx=x;xx<x1;xx++)
                {int i=yy*VW+xx;if(e.Visual.Pick[i]<0)continue;double d=(xx+.5-cx)*(xx+.5-cx)+(yy+.5-cy)*(yy+.5-cy);if(d<distance){best=i;distance=d;}}
                if(best<0)continue;
                c.Add(new CuiButton{Button={Color="0 0 0 0",Command=Cmd(e,"pick "+best)},Text={Text="",FontSize=1},RectTransform={AnchorMin=A((float)(x-left)/w,1f-(float)(y1-top)/h),AnchorMax=A((float)(x1-left)/w,1f-(float)(y-top)/h)}},"TSA.Picker");
            }
        }
        private Color32[] ProjectTattoo(Color32[] dst,int region,VisualMap map,Color32[] src,int sw,int sh,int px,int py,int scale,int rot,int opacity,string mode,bool clear,Job cancel,bool flipX=false,bool flipY=false)
        {
            double box=72*scale/100.0,sx=clear?1:box/sw,sy=clear?1:box/sh;
            if(!clear&&mode!="stretch")sx=sy=mode=="crop"?Math.Max(sx,sy):Math.Min(sx,sy);
            double a=rot*Math.PI/180,co=Math.Cos(a),si=Math.Sin(a);int offset=region==0?0:VHead;
            double bound=box*.5*(Math.Abs(co)+Math.Abs(si));
            int x0=Math.Max(0,(int)Math.Floor(px-bound)),x1=Math.Min(VW-1,(int)Math.Ceiling(px+bound));
            int y0=Math.Max(0,(int)Math.Floor(py-bound)),y1=Math.Min(VH-1,(int)Math.Ceiling(py+bound));
            long candidates=0;int samples=clear?1:SampleCount(sx,sy);float op=opacity/100f;
            for(int y=y0;y<=y1;y++)
            {
                if(cancel.Cancelled)return null;
                for(int x=x0;x<=x1;x++)
                {
                    int screen=y*VW+x,begin=map.Offsets[screen],end=map.Offsets[screen+1];
                    if(begin==end||(map.Pick[screen]<VHead)!=(region==0))continue;
                    candidates+=end-begin;
                    double dx=x+.5-px,dy=y+.5-py,rx=co*dx+si*dy,ry=-si*dx+co*dy;
                    if(Math.Abs(rx)>box*.5+.71||Math.Abs(ry)>box*.5+.71)continue;
                    if(clear){if(Math.Abs(rx)<=box*.5&&Math.Abs(ry)<=box*.5)for(int j=begin;j<end;j++)dst[map.Atlas[j]-offset]=new Color32(0,0,0,0);continue;}
                    float sa=0,sr=0,sg=0,sb=0;
                    SampleTransform(src,sw,sh,rx,ry,co,si,sx,sy,op,flipX,flipY,box*.5,samples,ref sa,ref sr,ref sg,ref sb);
                    if(sa<.001f)continue;
                    for(int j=begin;j<end;j++){int i=map.Atlas[j]-offset;Color32 bg=dst[i];float ba=bg.a*(1-sa/255f),oa=sa+ba;dst[i]=new Color32(ToByte((sr+ba*bg.r)/oa),ToByte((sg+ba*bg.g)/oa),ToByte((sb+ba*bg.b)/oa),ToByte(oa));}
                }
            }
            Interlocked.Add(ref candidateCount,candidates);return dst;
        }

        // Sampling quality is independent of the server performance profile.
        // Bounded 1x1 to 4x4 sampling for minification, with transparent-edge
        // premultiplication. The same result is previewed and exported losslessly.
        private static int SampleCount(double sx,double sy)
        {return Math.Max(1,Math.Min(4,(int)Math.Ceiling(1.0/Math.Max(.0001,Math.Min(sx,sy)))));}
        private static void SampleTransform(Color32[] src,int sw,int sh,double rx,double ry,double co,double si,double sx,double sy,float opacity,bool flipX,bool flipY,double clip,int samples,ref float a,ref float r,ref float g,ref float b)
        {
            float weight=opacity/(samples*samples);
            for(int iy=0;iy<samples;iy++)for(int ix=0;ix<samples;ix++)
            {
                double dx=(ix+.5)/samples-.5,dy=(iy+.5)/samples-.5;
                double x=rx+co*dx+si*dy,y=ry-si*dx+co*dy;
                if(Math.Abs(x)>clip||Math.Abs(y)>clip)continue;
                double u=(flipX?-x:x)/sx+sw*.5,v=(flipY?-y:y)/sy+sh*.5;
                SamplePremultiplied(src,sw,sh,u,v,weight,ref a,ref r,ref g,ref b);
            }
        }
        private static void SamplePremultiplied(Color32[] src,int w,int h,double u,double v,float op,ref float a,ref float r,ref float g,ref float b)
        {
            if(u<0||u>=w||v<0||v>=h)return;
            double fx=u-.5,fy=h-v-.5;int ix=(int)Math.Floor(fx),iy=(int)Math.Floor(fy);float tx=(float)(fx-ix),ty=(float)(fy-iy);
            for(int q=0;q<4;q++)
            {
                int x=q&1,y=q>>1;var c=src[ClampIndex(iy+y,h)*w+ClampIndex(ix+x,w)];
                float weight=(x==0?1-tx:tx)*(y==0?1-ty:ty)*c.a*op;
                a+=weight;r+=weight*c.r;g+=weight*c.g;b+=weight*c.b;
            }
        }
        private void DrawEditor(BasePlayer p,Editor e)
        {
            if(!EditorAllowed(p,e))return;
            var target=EditTarget(e);
            if((e.HasStage&&(target.tattooHeadCrc!=e.BaseHead||target.tattooBodyCrc!=e.BaseBody))||
               (e.PreviewSnapshot&&(target.tattooHeadCrc!=e.PreviewHead||target.tattooBodyCrc!=e.PreviewBody)))
            {Invalidate(e);ReleasePreview(e);e.Message="Tattoo changed externally. Preview again or discard the layer design.";}
            if(e.Visual!=null&&!e.Busy&&e.RenderJob==null)EnsureBodyPreview(p,e);
            int region=RegionIndex(e.Area);
            bool rebuild=!e.UiOpen||e.UiMap!=e.Visual||(e.Visual==null&&e.UiRegion!=region)
                ||e.UiZoom!=e.Zoom||e.UiZoomX!=e.ZoomX||e.UiZoomY!=e.ZoomY;
            if(rebuild)BuildEditorShell(p,e);
            CuiHelper.DestroyUi(p,"TSA.Controls.Content");
            var c=new CuiElementContainer();
            Group(c,"TSA.Controls","TSA.Controls.Content");
            Label(c,e.Remote?"TATTOO SIGN ARTIST  /  ADMIN STUDIO":"TATTOO SIGN ARTIST  /  CREATIVE STUDIO",.025f,.94f,.70f,.045f,20);
            if(e.Remote)
            {
                Label(c,"TARGET: "+SafeDisplay(target.displayName)+" / "+e.TargetId+(target.IsConnected?"":" [sleeping]"),.025f,.895f,.70f,.04f,13,TextAnchor.MiddleLeft,"1 .72 .35 1");
                Btn(c,e,"MODERATION","moderation",.74f,.94f,.13f,.04f);
            }
            Btn(c,e,e.ConfirmClose?"CONFIRM CLOSE":"CLOSE","close",.875f,.94f,.10f,.04f);
            Label(c,"01   IMAGE & TRANSFORM",.025f,.835f,.28f,.04f,15);
            Btn(c,e,e.Busy&&jobs.ContainsKey(e.Owner)?"CANCEL LOAD":"LOAD IMAGE",e.Busy&&jobs.ContainsKey(e.Owner)?"canceljob":"load",.025f,.73f,.265f,.043f);
            Label(c,e.Source==null?"Paste URL, press Enter, then Load":e.SourceName+" | source ready",.025f,.685f,.29f,.04f,12);
            Btn(c,e,"FIT","mode fit",.025f,.635f,.083f,.04f,e.Mode=="fit");
            Btn(c,e,"STRETCH","mode stretch",.115f,.635f,.085f,.04f,e.Mode=="stretch");
            Btn(c,e,"CROP","mode crop",.207f,.635f,.083f,.04f,e.Mode=="crop");
            NumericControl(c,e,"Scale (%)",e.Scale,"scale",.025f,.58f,10);
            NumericControl(c,e,"Rotation (deg)",e.Rotation,"rotation",.025f,.505f,15);
            NumericControl(c,e,"Opacity (%)",e.Opacity,"opacity",.025f,.43f,10);
            NumericControl(c,e,"Position X",e.X,"x",.025f,.355f,10);
            NumericControl(c,e,"Position Y",e.Y,"y",.025f,.28f,10);
            Btn(c,e,"FLIP H","flip x",.025f,.205f,.083f,.04f,e.FlipX);
            Btn(c,e,"FLIP V","flip y",.115f,.205f,.085f,.04f,e.FlipY);
            Btn(c,e,"RESET","reset",.207f,.205f,.083f,.04f);
            Label(c,e.Visual!=null?"02   BODY PLACEMENT":"02   UV PLACEMENT",.32f,.835f,.36f,.04f,15,TextAnchor.MiddleCenter);
            if(e.Visual!=null)
            {
                Btn(c,e,"MALE","gender male",.32f,.79f,.085f,.04f,e.Gender=="male");
                Btn(c,e,"FEMALE","gender female",.41f,.79f,.085f,.04f,e.Gender=="female");
                Btn(c,e,"FRONT","view front",.32f,.745f,.083f,.04f,e.Side=="front");
                Btn(c,e,"BACK","view back",.41f,.745f,.083f,.04f,e.Side=="back");
                Btn(c,e,"SIDE A","view side-a",.50f,.745f,.083f,.04f,e.Side=="side-a");
                Btn(c,e,"SIDE B","view side-b",.59f,.745f,.083f,.04f,e.Side=="side-b");
                Label(c,e.VX<0?"Click or drag to place a tattoo":e.Area.Texture.ToUpperInvariant()+" | "+(e.VX+e.X)+", "+(e.VY+e.Y),.32f,.17f,.36f,.03f,12,TextAnchor.MiddleCenter);
                int[] zooms={100,150,200,400};
                for(int i=0;i<zooms.Length;i++)Btn(c,e,zooms[i]+"%","zoom "+zooms[i],.32f+i*.09f,.125f,.083f,.037f,e.Zoom==zooms[i]);
                Btn(c,e,"UV MODE","uv",.50f,.79f,.173f,.04f);
            }
            else
            {
                Btn(c,e,"HEAD","region head",.32f,.79f,.083f,.04f,e.Name=="head");
                Btn(c,e,"BODY","region body",.41f,.79f,.083f,.04f,e.Name=="body");
                Btn(c,e,"VISUAL MODE","visual",.50f,.79f,.173f,.04f);
                Btn(c,e,"FRONT","side front",.32f,.745f,.083f,.04f,e.Side=="front");
                Btn(c,e,"BACK","side back",.41f,.745f,.083f,.04f,e.Side=="back");
                Label(c,"UV atlas | "+e.Name,.32f,.17f,.36f,.035f,12,TextAnchor.MiddleCenter);
                var names=new List<string>();
                if(settings.Regions!=null)foreach(var pair in settings.Regions)if(SafeName(pair.Key)&&ValidRegion(pair.Value)&&pair.Value.Side==e.Side)names.Add(pair.Key);
                names.Sort(StringComparer.Ordinal);e.Page=Math.Max(0,Math.Min(e.Page,(Math.Max(1,names.Count)-1)/3));
                for(int i=0;i<3&&e.Page*3+i<names.Count;i++)Btn(c,e,names[e.Page*3+i],"region "+names[e.Page*3+i],.32f+i*.12f,.125f,.115f,.037f,e.Name==names[e.Page*3+i]);
                if(names.Count>3){Btn(c,e,"<","page -1",.50f,.745f,.08f,.04f);Btn(c,e,">","page 1",.59f,.745f,.083f,.04f);}
            }
            Label(c,"03   DESIGN LAYERS",.705f,.835f,.27f,.04f,15);
            Label(c,"Existing tattoos are the protected base",.705f,.785f,.27f,.035f,12);
            Btn(c,e,"KEEP LAYER","layerkeep",.705f,.73f,.16f,.043f,ActivePlaced(e));
            Btn(c,e,"DISCARD ACTIVE","discardactive",.87f,.73f,.105f,.043f);
            Label(c,e.Source==null?"No active image":ActivePlaced(e)?"Active placement (editable)":"Active image (not placed)",.705f,.68f,.27f,.035f,12);
            for(int i=0;i<e.Layers.Count;i++)
            {
                var layer=e.Layers[i];float y=.625f-i*.055f;
                Btn(c,e,(i+1)+". "+layer.Name+" / "+layer.View,"layeredit "+i,.705f,y,.216f,.045f);
                Btn(c,e,"X","layerdel "+i,.926f,y,.049f,.045f);
            }
            Label(c,"Layers are editable until Apply.\nHead and body are applied separately.",.705f,.265f,.27f,.07f,12);
            if(!e.Remote)
            {
                Btn(c,e,"SAVE","draft save",.705f,.205f,.085f,.043f);
                Btn(c,e,"RESUME","draft load",.795f,.205f,.085f,.043f);
                Btn(c,e,e.ConfirmDeleteDraft?"CONFIRM":"DEL DRAFT","draft delete",.885f,.205f,.09f,.043f);
            }
            if(settings.EnableNative3D)Btn(c,e,"NATIVE 3D (SEPARATE)","native",.705f,.15f,.27f,.042f);
            Btn(c,e,"PREVIEW","preview",.025f,.105f,.125f,.05f);
            Btn(c,e,"CLEAR AREA","clear",.158f,.105f,.132f,.05f);
            Btn(c,e,"UNDO","undo",.705f,.105f,.13f,.04f,e.HasUndo);
            Btn(c,e,"REDO","redo",.845f,.105f,.13f,.04f,e.Redo.Count>0);
            Btn(c,e,"DISCARD DESIGN","discard",.025f,.045f,.17f,.045f);
            Btn(c,e,e.ApplyQueued?"APPLY QUEUED":e.Busy?"WORKING":e.HasStage?"APPLY TATTOO":"APPLY (PREVIEW FIRST)","apply",.70f,.045f,.275f,.05f,e.HasStage&&!e.Busy);
            SendUi(p,c);UpdatePreviewUi(p,e);UpdateEditorStatus(p,e);
        }
        private void UpdateEditorStatus(BasePlayer p,Editor e)
        {
            if(p==null||e.Closed||!e.UiOpen||!p.IsConnected)return;
            CuiHelper.DestroyUi(p,"TSA.Status");var c=new CuiElementContainer();
            string status=e.ConfirmClose?"Unsaved design. Press Confirm Close again, or keep editing.":
                e.ApplyQueued?"Apply queued; waiting for a free worker.":e.RenderJob!=null&&!e.Busy?"Rendering latest placement...":e.Message;
            c.Add(new CuiLabel{Text={Text=status,FontSize=12,Align=TextAnchor.MiddleLeft,Color="0.88 0.93 0.96 1"},
                RectTransform={AnchorMin="0.205 0.035",AnchorMax="0.69 0.103"}},EditorRoot,"TSA.Status");
            SendUi(p,c);
        }
        private static void Group(CuiElementContainer c,string parent,string name)
        {c.Add(new CuiElement{Parent=parent,Name=name,Components={new CuiRectTransformComponent{AnchorMin="0 0",AnchorMax="1 1"}}});}
        private void SendUi(BasePlayer p,CuiElementContainer c)
        {
            string json=CuiHelper.ToJson(c,false);uiBytes+=System.Text.Encoding.UTF8.GetByteCount(json);uiMessages++;CuiHelper.AddUi(p,json);
        }
        private void BuildEditorShell(BasePlayer p,Editor e)
        {
            CuiHelper.DestroyUi(p,EditorRoot);var c=new CuiElementContainer();
            c.Add(new CuiPanel { Image={Color="0.075 0.095 0.12 0.98"},RectTransform={AnchorMin="0.025 0.035",AnchorMax="0.975 0.965"},CursorEnabled=true,KeyboardEnabled=true },"Overlay",EditorRoot);
            Group(c,EditorRoot,"TSA.Controls");
            c.Add(new CuiLabel { Text={Text="Made by Snus",FontSize=12,Align=TextAnchor.MiddleRight,Color="0.68 0.75 0.81 1"},RectTransform={AnchorMin="0.76 0.005",AnchorMax="0.975 0.035"} },EditorRoot,"TSA.Credit");
            c.Add(new CuiPanel{Image={Color="0.13 0.17 0.21 1"},RectTransform={AnchorMin="0.025 0.785",AnchorMax="0.29 0.828"}},EditorRoot,"TSA.URL");
            c.Add(new CuiElement {Parent="TSA.URL",Name="TSA.Input",Components={new CuiInputFieldComponent{Text=e.Url,Command=Cmd(e,"url"),CharsLimit=2048,FontSize=13,Align=TextAnchor.MiddleLeft,Color="0.94 0.96 1 1",NeedsKeyboard=true},new CuiRectTransformComponent{AnchorMin="0.02 0",AnchorMax="0.98 1"}}});
            // Visual mode renders staged UV data back onto a precomputed mesh view; UV mode shows the atlas.
            int halfWidth=e.Visual!=null?110:RegionIndex(e.Area)==0?112:152;int halfHeight=e.Visual!=null?176:RegionIndex(e.Area)==0?112:76;
            c.Add(new CuiPanel{Image={Color="0.30 0.32 0.34 1"},RectTransform={AnchorMin="0.497 0.47",AnchorMax="0.497 0.47",OffsetMin=(-halfWidth).ToString(CultureInfo.InvariantCulture)+" "+(-halfHeight).ToString(CultureInfo.InvariantCulture),OffsetMax=halfWidth.ToString(CultureInfo.InvariantCulture)+" "+halfHeight.ToString(CultureInfo.InvariantCulture)}},EditorRoot,"TSA.Preview");
            Group(c,"TSA.Preview","TSA.ImageLayer");Group(c,"TSA.Preview","TSA.OutlineLayer");Group(c,"TSA.Preview","TSA.Picker");
            if(e.Visual!=null)DrawBodyPicker(c,e);
            SendUi(p,c);e.UiOpen=true;e.UiMap=e.Visual;e.UiRegion=RegionIndex(e.Area);e.UiCrc=uint.MaxValue;e.UiOutline=null;e.DragName=null;e.UiZoom=e.Zoom;e.UiZoomX=e.ZoomX;e.UiZoomY=e.ZoomY;
        }
        private void UpdatePreviewUi(BasePlayer p,Editor e)
        {
            if(e.UiCrc!=e.PreviewCrc)
            {
                CuiHelper.DestroyUi(p,"TSA.Image.Content");var c=new CuiElementContainer();Group(c,"TSA.ImageLayer","TSA.Image.Content");
                if(e.PreviewCrc!=0)c.Add(new CuiElement{Parent="TSA.Image.Content",Name="TSA.Preview.Image",Components={new CuiRawImageComponent{Png=e.PreviewCrc.ToString(CultureInfo.InvariantCulture),Color="1 1 1 1"},new CuiRectTransformComponent{AnchorMin="0 0",AnchorMax="1 1"}}});
                else c.Add(new CuiLabel{Text={Text="Preview not rendered",FontSize=13,Align=TextAnchor.MiddleCenter,Color="0.9 0.9 0.9 1"},RectTransform={AnchorMin="0 0",AnchorMax="1 1"}},"TSA.Image.Content");
                SendUi(p,c);e.UiCrc=e.PreviewCrc;
            }
            string outline=e.Visual!=null?e.VX+":"+e.VY+":"+e.X+":"+e.Y+":"+e.Scale+":"+e.Rotation:e.Area.X+":"+e.Area.Y+":"+e.Area.Width+":"+e.Area.Height;
            if(outline==e.UiOutline)return;
            CuiHelper.DestroyUi(p,"TSA.Outline.Content");var o=new CuiElementContainer();Group(o,"TSA.OutlineLayer","TSA.Outline.Content");
            int aw=WidthFor(RegionIndex(e.Area)),ah=HeightFor(RegionIndex(e.Area));
            if(e.Visual!=null&&e.VX>=0){float cw=CropWidth(e),ch=CropHeight(e),cx=(e.VX+e.X-CropLeft(e))/cw,cy=1f-(e.VY+e.Y-CropTop(e))/ch;double a=e.Rotation*Math.PI/180;float half=(float)(36*e.Scale/100.0*(Math.Abs(Math.Cos(a))+Math.Abs(Math.Sin(a))));float l=Math.Max(0,cx-half/cw),b=Math.Max(0,cy-half/ch),r=Math.Min(1,cx+half/cw),t=Math.Min(1,cy+half/ch);if(r>l&&t>b)Outline(o,l,b,r,t);}
            else if(e.Visual==null&&(e.Area.Width<aw||e.Area.Height<ah))Outline(o,(float)e.Area.X/aw,1f-(float)(e.Area.Y+e.Area.Height)/ah,(float)(e.Area.X+e.Area.Width)/aw,1f-(float)e.Area.Y/ah);
            SendUi(p,o);e.UiOutline=outline;
            UpdateDragMarker(p,e);
        }
        private void UpdateDragMarker(BasePlayer p,Editor e)
        {
            if(e.DragName!=null){CuiHelper.DestroyUi(p,e.DragName);e.DragName=null;}
            if(!settings.EnableDragPlacement||e.Visual==null||e.VX<0)return;
            float cx=(e.VX+e.X+.5f-CropLeft(e))/CropWidth(e),cy=1f-(e.VY+e.Y+.5f-CropTop(e))/CropHeight(e);if(cx<0||cx>1||cy<0||cy>1)return;
            e.DragName="TSA.Drag."+e.Token+"."+(++e.DragRevision);
            var c=new CuiElementContainer();
            c.Add(new CuiElement{Parent="TSA.Preview",Name=e.DragName,Components={
                new CuiImageComponent{Color="0.16 0.85 0.78 0.85"},
                new CuiRectTransformComponent{AnchorMin=A(cx,cy),AnchorMax=A(cx,cy),OffsetMin="-5 -5",OffsetMax="5 5"},
                new CuiDraggableComponent{LimitToParent=true,ParentLimitIndex=1,DropAnywhere=true,AllowSwapping=false,DragAlpha=0.75f,PositionRPC=CommunityEntity.DraggablePositionSendType.NormalizedParent}
            }});SendUi(p,c);
        }
        private void OnCuiDraggableDrag(BasePlayer p,string name,Vector3 position,CommunityEntity.DraggablePositionSendType type)
        {
            Editor e;
            if(!settings.EnableDragPlacement||p==null||!editors.TryGetValue(p.userID,out e)||!EditorAllowed(p,e)||e.DragName==null||name!=e.DragName||e.Visual==null)return;
            if(e.Busy||jobs.ContainsKey(p.userID)||!EditorReady(p,e)){e.UiOutline=null;return;}
            if(type!=CommunityEntity.DraggablePositionSendType.NormalizedParent||float.IsNaN(position.x)||float.IsNaN(position.y)||float.IsInfinity(position.x)||float.IsInfinity(position.y)||position.x<0||position.x>1||position.y<0||position.y>1){e.UiOutline=null;DrawEditor(p,e);return;}
            int x=CropLeft(e)+Math.Min(CropWidth(e)-1,(int)(position.x*CropWidth(e))),y=CropTop(e)+Math.Min(CropHeight(e)-1,(int)((1-position.y)*CropHeight(e))),pick=e.Visual.Pick[y*VW+x];
            if(pick<0){e.UiOutline=null;e.Message="Drop the marker on the body.";DrawEditor(p,e);return;}
            int n=pick<VHead?0:1;if(!CanPickRegion(e,n)){e.UiOutline=null;DrawEditor(p,e);return;}e.Last=Time.realtimeSinceStartup;e.VX=x;e.VY=y;e.X=e.Y=0;
            e.Area=new Region{Texture=n==0?"head":"body",Width=WidthFor(n),Height=HeightFor(n)};e.Name=e.Area.Texture;
            Invalidate(e);e.UiOutline=null;e.Message="Placement moved. Preview updating.";DrawEditor(p,e);ScheduleVisualPreview(p,e);
        }
        private void Outline(CuiElementContainer c,float l,float b,float r,float t)
        {
            const string color="0.20 0.94 0.84 0.9";
            foreach(var edge in new[]{new[]{l,b,r,Math.Min(t,b+.006f)},new[]{l,Math.Max(b,t-.006f),r,t},new[]{l,b,Math.Min(r,l+.004f),t},new[]{Math.Max(l,r-.004f),b,r,t}})
                c.Add(new CuiPanel{Image={Color=color},RectTransform={AnchorMin=A(edge[0],edge[1]),AnchorMax=A(edge[2],edge[3])}},"TSA.Outline.Content");
        }
        private void NumericControl(CuiElementContainer c,Editor e,string label,int value,string key,float x,float y,int coarse)
        {
            Label(c,label,x,y,.265f,.025f,12);
            Btn(c,e,"-"+coarse,"step "+key+" -"+coarse,x,y-.035f,.046f,.033f);
            Btn(c,e,"-1","step "+key+" -1",x+.05f,y-.035f,.039f,.033f);
            c.Add(new CuiPanel{Image={Color="0.12 0.16 0.20 1"},RectTransform={AnchorMin=A(x+.093f,y-.035f),AnchorMax=A(x+.171f,y-.002f)}},"TSA.Controls.Content","TSA.Value."+key);
            c.Add(new CuiElement{Parent="TSA.Value."+key,Components={new CuiInputFieldComponent{Text=value.ToString(CultureInfo.InvariantCulture),Command=Cmd(e,"value "+key),CharsLimit=7,FontSize=13,Align=TextAnchor.MiddleCenter,Color="0.94 0.96 1 1",NeedsKeyboard=true},new CuiRectTransformComponent{AnchorMin="0 0",AnchorMax="1 1"}}});
            Btn(c,e,"+1","step "+key+" 1",x+.175f,y-.035f,.039f,.033f);
            Btn(c,e,"+"+coarse,"step "+key+" "+coarse,x+.218f,y-.035f,.047f,.033f);
        }
        private bool TransformValue(Editor e,string key,int value,bool relative)
        {
            int old;
            switch(key){case "scale":old=e.Scale;break;case "rotation":old=e.Rotation;break;case "opacity":old=e.Opacity;break;case "x":old=e.X;break;case "y":old=e.Y;break;default:return false;}
            long n=relative?(long)old+value:value;
            switch(key)
            {
                case "scale":e.Scale=(int)Math.Max(1,Math.Min(500,n));break;
                case "rotation":e.Rotation=(int)((n%360+360)%360);break;
                case "opacity":e.Opacity=(int)Math.Max(0,Math.Min(100,n));break;
                case "x":if(e.Visual!=null&&e.VX<0)return false;e.X=(int)(e.Visual!=null?Math.Max(-e.VX,Math.Min(VW-1-e.VX,n)):Math.Max(-e.Area.Width,Math.Min(e.Area.Width,n)));break;
                case "y":if(e.Visual!=null&&e.VY<0)return false;e.Y=(int)(e.Visual!=null?Math.Max(-e.VY,Math.Min(VH-1-e.VY,n)):Math.Max(-e.Area.Height,Math.Min(e.Area.Height,n)));break;
            }
            return true;
        }
        private bool PreservePlacementBeforeSwitch(Editor e)
        {
            if(e.StageIsClear){e.Message="Apply or discard the staged clear before switching views.";return false;}
            if(!ActivePlaced(e))return true;
            return KeepActiveLayer(e);
        }
        [ConsoleCommand("tsa.editor")]
        private void EditorInput(ConsoleSystem.Arg arg)
        {
            var p=arg.Player(); Editor e;
            if(p==null||!editors.TryGetValue(p.userID,out e)||arg.GetString(0,"")!=e.Token)return;
            if(!EditorAllowed(p,e)){CloseEditor(p);return;}
            string op=arg.GetString(1,""),v=arg.GetString(2,"");e.Last=Time.realtimeSinceStartup;
            if(op=="close"||op=="moderation"&&e.Remote)
            {
                if((HasUnsaved(e)||e.Busy)&&!e.ConfirmClose){e.ConfirmClose=true;DrawEditor(p,e);return;}
                if(op=="moderation")OpenModeration(p,e.TargetId);else CloseEditor(p);return;
            }
            if(op=="canceljob")
            {
                Job job;if(jobs.TryGetValue(e.Owner,out job)&&job.Editor==e){Cancel(job);e.Message="Cancelling download...";UpdateEditorStatus(p,e);}return;
            }
            if(e.Busy||jobs.ContainsKey(p.userID))return;
            if(!EditorReady(p,e))return;
            e.ConfirmClose=false;
            if(op!="draft"||v!="delete")e.ConfirmDeleteDraft=false;
            if(op=="native"){StartNativeEditor(p,EditTarget(e),e.Remote,e);return;}
            if(op=="url"){if(v.Length<=2048){e.Url=v;e.Message="URL saved. Press Load Image.";UpdateEditorStatus(p,e);}return;}
            if(op=="load"){if(e.RenderJob!=null){e.Message="Wait for preview before loading another image.";UpdateEditorStatus(p,e);return;}if(e.Layers.Count>=settings.MaxDraftLayers){e.Message="Layer limit reached. Apply or edit an existing layer.";UpdateEditorStatus(p,e);return;}StartEditorLoad(p,e);return;}
            if(op=="preview"||op=="clear"){StartRender(p,e,op=="clear");return;}
            if(op=="apply"){CommitEditor(p,e);DrawEditor(p,e);return;}
            if(op=="undo"||op=="redo")
            {
                if(HasUnsaved(e)){e.Message="Apply or discard the uncommitted design before changing saved history.";DrawEditor(p,e);return;}
                UndoEditor(p,e,op=="redo");DrawEditor(p,e);return;
            }
            int d;
            if(op=="draft"&&!e.Remote){StartDraftOperation(p,e,v);return;}
            if(op=="discard"){ResetDesign(e);e.Message="Uncommitted design discarded. Saved tattoos unchanged.";DrawEditor(p,e);return;}
            if(op=="discardactive"){ResetActive(e);if(e.Layers.Count==0)e.LayerRegion=-1;Invalidate(e);ReleasePreview(e);e.Message="Active placement discarded.";DrawEditor(p,e);ScheduleVisualPreview(p,e);return;}
            if(op=="layerkeep"){KeepActiveLayer(e);DrawEditor(p,e);ScheduleVisualPreview(p,e);return;}
            if(op=="layeredit"&&int.TryParse(v,out d)){SelectLayer(p,e,d);DrawEditor(p,e);ScheduleVisualPreview(p,e);return;}
            if(op=="layerdel"&&int.TryParse(v,out d)&&d>=0&&d<e.Layers.Count)
            {
                e.Layers.RemoveAt(d);if(e.LayerSlot>d)e.LayerSlot--;if(e.Layers.Count==0&&!ActivePlaced(e))e.LayerRegion=-1;
                Invalidate(e);ReleasePreview(e);e.Message="Layer removed from draft.";DrawEditor(p,e);ScheduleVisualPreview(p,e);return;
            }
            if(op=="zoom"&&int.TryParse(v,out d)&&(d==100||d==150||d==200||d==400)){SetZoom(e,d);DrawEditor(p,e);if(!e.StageIsClear)ScheduleVisualPreview(p,e);return;}
            if(op=="visual"||op=="uv"||op=="gender"&&e.Visual!=null&&(v=="male"||v=="female")||op=="view"&&e.Visual!=null&&(v=="front"||v=="back"||v=="side-a"||v=="side-b"))
            {
                if((op=="view"&&v==e.Side)||(op=="gender"&&v==e.Gender))return;
                // Verify the new map exists before freezing the active layer.
                if(op!="uv"){try{GetVisualMap(op=="gender"?v:e.Gender,op=="view"?v:op=="gender"?e.Side:"front");}catch(Exception ex){e.Message="Visual assets unavailable: "+ex.Message;DrawEditor(p,e);return;}}
                if(!PreservePlacementBeforeSwitch(e)){DrawEditor(p,e);return;}
                if(op=="uv")
                {
                    Invalidate(e);ReleasePreview(e);e.Visual=null;e.Side="front";int n=e.LayerRegion<0?1:e.LayerRegion;e.Name=n==0?"head":"body";
                    e.Area=new Region{Texture=e.Name,Side=e.Side,Width=WidthFor(n),Height=HeightFor(n)};e.X=e.Y=0;e.Zoom=100;e.UiOpen=false;
                }
                else SetVisual(p,e,op=="gender"?v:e.Gender,op=="view"?v:op=="gender"?e.Side:"front");
                DrawEditor(p,e);ScheduleVisualPreview(p,e);return;
            }
            if(op=="pick"&&e.Visual!=null&&int.TryParse(v,out d)&&d>=0&&d<VW*VH&&e.Visual.Pick[d]>=0)
            {
                int n=e.Visual.Pick[d]<VHead?0:1;if(!CanPickRegion(e,n)){DrawEditor(p,e);return;}
                e.VX=d%VW;e.VY=d/VW;e.X=e.Y=0;e.Area=new Region{Texture=n==0?"head":"body",Width=WidthFor(n),Height=HeightFor(n)};e.Name=e.Area.Texture;
                Invalidate(e);e.Message="Location selected. Load or adjust the image.";DrawEditor(p,e);ScheduleVisualPreview(p,e);return;
            }
            if(e.Visual!=null&&(op=="side"||op=="region"||op=="page"))return;
            if(op=="side"&&(v=="front"||v=="back")){e.Side=v;e.Page=0;DrawEditor(p,e);return;}
            if(op=="page"&&int.TryParse(v,out d)&&Math.Abs((long)d)==1){e.Page+=d;DrawEditor(p,e);return;}
            if(op=="region")
            {
                Region r=null;
                if(v=="head"||v=="body"){int n=v=="head"?0:1;r=new Region{Texture=v,Side=e.Side,Width=WidthFor(n),Height=HeightFor(n)};}
                else if(settings.Regions!=null&&SafeName(v))settings.Regions.TryGetValue(v,out r);
                if(!ValidRegion(r)||r.Side!=e.Side)return;
                if(e.StageIsClear){e.Message="Apply or discard the staged clear before changing UV regions.";DrawEditor(p,e);return;}
                if(!CanPickRegion(e,RegionIndex(r))){DrawEditor(p,e);return;}
                if(RegionIndex(e.Area)!=RegionIndex(r))ReleasePreview(e);e.Area=CopyRegion(r);e.Name=v;e.Scale=100;e.Rotation=e.X=e.Y=0;e.Opacity=100;
            }
            else if(op=="mode"){string mode;if(!TryMode(v,out mode))return;e.Mode=mode;}
            else if(op=="flip"&&(v=="x"||v=="y")){if(v=="x")e.FlipX=!e.FlipX;else e.FlipY=!e.FlipY;}
            else if(op=="reset"){e.Scale=e.Opacity=100;e.Rotation=e.X=e.Y=0;e.FlipX=e.FlipY=false;}
            else if(op=="step"||op=="value"){if(!int.TryParse(arg.GetString(3,""),NumberStyles.Integer,CultureInfo.InvariantCulture,out d)||op=="step"&&Math.Abs((long)d)>90||!TransformValue(e,v,d,op=="step"))return;}
            else if(int.TryParse(v,out d)&&Math.Abs((long)d)==1){if(!TransformValue(e,op,d,true))return;}
            else return;
            Invalidate(e);e.Message="Placement changed. Accurate preview updating.";DrawEditor(p,e);ScheduleVisualPreview(p,e);
        }
        private void ScheduleVisualPreview(BasePlayer p,Editor e)
        {
            if(e.Closed||!CanRenderDesign(e))return;
            QueuePreview(p,e,false);
        }
        private void QueuePreview(BasePlayer p,Editor e,bool clear)
        {
            int revision=++e.DebounceRevision;
            if(e.PreviewTimer!=null)e.PreviewTimer.Destroy();
            e.PreviewTimer=timer.Once(debounceMs/1000f,()=>{e.PreviewTimer=null;Editor current;if(!stopping&&EditorAllowed(p,e)&&editors.TryGetValue(p.userID,out current)&&current==e&&!e.Closed&&e.DebounceRevision==revision&&!e.HasStage)StartRender(p,e,clear);});
        }
        private void StartEditorLoad(BasePlayer p,Editor e)
        {
            Uri uri; if(!TryUrl(e.Url,out uri)){e.Message="Enter a public HTTPS image URL and press Enter first.";DrawEditor(p,e);return;}
            float last,now=Time.realtimeSinceStartup;
            if(jobs.Count>=settings.MaxConcurrentImports || (cooldown.TryGetValue(p.userID,out last)&&now-last<settings.CooldownSeconds)){e.Message="Import limit or cooldown active.";DrawEditor(p,e);return;}
            cooldown[p.userID]=now; e.Busy=true;e.Message="Downloading source...";e.LastProgress=0;
            var j=new Job{Editor=e,ResizeMode=e.Mode,Background=new Color32(0,0,0,0)};jobs[p.userID]=j;
            DrawEditor(p,e);
            try{j.Routine=ServerMgr.Instance.StartCoroutine(Import(p,p.userID,j,null,uri));}catch(Exception ex){jobs.Remove(p.userID);DisposeRequest(j);e.Busy=false;e.Message="Could not start download: "+ex.Message;DrawEditor(p,e);}
        }
        private void LoadEditorSource(BasePlayer p,Editor e,byte[] raw)
        {
            string fmt,err;int w,h;Texture2D t=null;
            if(!InspectImage(raw,out fmt,out w,out h,out err)){e.Message=fmt+": "+err;return;}
            if((fmt=="JPEG"&&!settings.AllowJpegInput)||w>settings.MaxImageDimension||h>settings.MaxImageDimension||(long)w*h>Math.Min(settings.MaxSourcePixels,4194304)){e.Message="Source too large or format disabled. GUI limit: 4,194,304 pixels.";return;}
            try{
                if(SourceBytes(e,e.Source)+(long)w*h*4>settings.MaxEditorSourceMiB*1048576L)
                    throw new Exception("Source memory budget reached. Apply or remove layers first.");
                t=new Texture2D(2,2,TextureFormat.RGBA32,false);
                if(!t.LoadImage(raw,false)||t.width!=w||t.height!=h)throw new Exception("Decode failed.");
                var pixels=t.GetPixels32();if(pixels==null||pixels.Length!=w*h)throw new Exception("Unexpected pixel count.");
                Invalidate(e);e.Source=pixels;e.SW=w;e.SH=h;e.SourceName=fmt+" "+w+"x"+h;e.Message=e.SourceName+" loaded. Select or adjust placement.";e.UiOpen=false;
            }
            catch(Exception ex){e.Message="Decode failed: "+ex.Message+". Previous source retained."; }finally{if(t!=null)UnityEngine.Object.Destroy(t);}
        }
        private Color32[] DecodeExisting(BasePlayer p,int region)
        {
            int w=WidthFor(region),h=HeightFor(region);byte[] raw=Existing(p,region);
            if(raw.Length==0)return new Color32[w*h];
            Texture2D t=null;
            try{t=new Texture2D(2,2,TextureFormat.RGBA32,false);if(!t.LoadImage(raw,false)||t.width>w||t.height>h)throw new Exception("Existing texture cannot be decoded.");var pix=t.GetPixels32();if(t.width==w&&t.height==h)return pix;throw new Exception("Existing texture is not native-sized. Export or replace it with a full-size texture before region editing.");}
            finally{if(t!=null)UnityEngine.Object.Destroy(t);}
        }
        private byte[] EncodePixels(Color32[] pixels,int w,int h)
        {
            Texture2D t=null;try{t=new Texture2D(w,h,TextureFormat.RGBA32,false);t.SetPixels32(pixels);return t.EncodeToPNG();}finally{if(t!=null)UnityEngine.Object.Destroy(t);}
        }
        private Color32[] GetCachedExisting(BasePlayer p,Editor e,int n)
        {
            uint crc=n==0?p.tattooHeadCrc:p.tattooBodyCrc;var pixels=n==0?e.CachedHead:e.CachedBody;
            if(crc==0)
            {
                // Shared immutable transparent canvas; projection always writes into a private work buffer.
                if(n==0){if(blankHead==null)blankHead=new Color32[VHead];e.CachedHead=null;return blankHead;}
                if(blankBody==null)blankBody=new Color32[VBody];e.CachedBody=null;return blankBody;
            }
            if(pixels!=null&&crc==(n==0?e.CachedHeadCrc:e.CachedBodyCrc))return pixels;
            long started=Stopwatch.GetTimestamp();pixels=DecodeExisting(p,n);mainDecodeTicks+=Stopwatch.GetTimestamp()-started;
            if(n==0){e.CachedHead=pixels;e.CachedHeadCrc=crc;}else{e.CachedBody=pixels;e.CachedBodyCrc=crc;}
            return pixels;
        }
        private sealed class RenderResult { public Color32[] Pixels;public byte[] Preview; }
        private void StartRender(BasePlayer p,Editor e,bool clear)
        {
            if(e.Closed||e.Busy||jobs.ContainsKey(p.userID)||!EditorReady(p,e))return;
            var target=EditTarget(e);
            if(!DesignMatchesBase(e)){e.Message="Saved tattoos changed. Discard the design before starting over.";DrawEditor(p,e);return;}
            if(clear&&e.LayerRegion>=0){e.Message="Apply or discard the layer stack before clearing saved tattoos.";DrawEditor(p,e);return;}
            if(clear&&e.Visual!=null&&e.VX<0){e.Message="Select a body location before staging a clear.";DrawEditor(p,e);return;}
            if(!clear&&!CanRenderDesign(e)){e.Message="Load an image and select a location first.";DrawEditor(p,e);return;}
            if(!ValidRegion(e.Area))return;
            if(e.RenderJob!=null){e.RenderJob.Cancelled=true;e.PendingRender=true;e.PendingClear=clear;return;}
            if(e.PreviewSnapshot&&(target.tattooHeadCrc!=e.PreviewHead||target.tattooBodyCrc!=e.PreviewBody))
                ReleasePreview(e);
            if(Volatile.Read(ref workerCount)>=workerLimit){e.StagePixels=null;e.StageClear=false;e.Message="Preview queued.";DrawEditor(p,e);QueuePreview(p,e,clear);return;}
            e.DebounceRevision++;if(e.PreviewTimer!=null){e.PreviewTimer.Destroy();e.PreviewTimer=null;}e.VisualRevision++;e.StagePixels=null;e.StageClear=false;e.StageIsClear=false;e.ApplyQueued=false;e.BaseHead=target.tattooHeadCrc;e.BaseBody=target.tattooBodyCrc;
            e.LastRender=Time.realtimeSinceStartup;e.RenderJob=new Job();DrawEditor(p,e);
            try{e.Render=ServerMgr.Instance.StartCoroutine(RenderEditor(p,e,clear,e.RenderJob));}catch(Exception ex){e.RenderJob=null;e.Message=ex.Message;DrawEditor(p,e);}
        }
        private IEnumerator RenderEditor(BasePlayer p,Editor e,bool clear,Job cancel)
        {
            int revision=e.VisualRevision;bool completed=false;
            var target=EditTarget(e);
            try
            {
                int n=RegionIndex(e.Area),w=WidthFor(n),h=HeightFor(n);Color32[] original=null,other=null;string err=null;
                var visual=e.Visual;
                try{original=GetCachedExisting(target,e,n);if(visual!=null)other=GetCachedExisting(target,e,1-n);}catch(Exception ex){err=ex.Message;}
                if(original==null||(visual!=null&&other==null)){e.Message=err??"Could not read existing tattoo.";yield break;}
                var r=CopyRegion(e.Area);var active=SnapshotLayer(e);var layers=DesignLayers(e);
                int cropLeft=CropLeft(e),cropTop=CropTop(e),cropW=CropWidth(e),cropH=CropHeight(e);
                if(!clear&&layers.Length==0){e.Message="No placed layers.";yield break;}
                foreach(var layer in layers)if(RegionIndex(layer.Area)!=n){e.Message="Layer region conflict. Discard or choose the matching region.";yield break;}
                // At most one render per editor. StagePixels is cleared before this buffer can be reused.
                if(e.WorkPixels==null||e.WorkPixels.Length!=original.Length)e.WorkPixels=new Color32[original.Length];
                var scratch=e.WorkPixels;
                Interlocked.Increment(ref workerCount);
                var work=Task.Run(()=>{
                    long started=Stopwatch.GetTimestamp();
                    try{
                        if(cancel.Cancelled)return null;
                        Array.Copy(original,scratch,original.Length);var pixels=scratch;
                        Color32[] result=pixels;
                        if(clear)result=active.Map!=null?ProjectTattoo(pixels,n,active.Map,null,0,0,active.VX+active.X,active.VY+active.Y,active.Scale,active.Rotation,active.Opacity,active.Mode,true,cancel):Composite(pixels,w,h,r,null,0,0,active.Scale,active.Rotation,active.Opacity,active.X,active.Y,active.Mode,true,cancel);
                        else foreach(var layer in layers)
                        {
                            if(cancel.Cancelled)return null;
                            result=layer.Map!=null?ProjectTattoo(result,n,layer.Map,layer.Source,layer.SW,layer.SH,layer.VX+layer.X,layer.VY+layer.Y,layer.Scale,layer.Rotation,layer.Opacity,layer.Mode,false,cancel,layer.FlipX,layer.FlipY):Composite(result,w,h,layer.Area,layer.Source,layer.SW,layer.SH,layer.Scale,layer.Rotation,layer.Opacity,layer.X,layer.Y,layer.Mode,false,cancel,layer.FlipX,layer.FlipY);
                            if(result==null)return null;
                        }
                        if(result==null||cancel.Cancelled)return null;
                        int pw=visual!=null?cropW:n==0?512:1024,ph=visual!=null?cropH:512;
                        var rendered=visual!=null?CropPreview(MakeBodyPreview(visual,n==0?result:other,n==1?result:other),cropLeft,cropTop,cropW,cropH):ResizePixels(result,w,h,pw,ph,"stretch",new Color32(0,0,0,0),cancel);
                        if(rendered==null||cancel.Cancelled)return null;
                        var bytes=EncodeManagedPng(rendered,pw,ph,cancel);
                        if(bytes==null)return null;
                        Interlocked.Increment(ref renderCount);Interlocked.Add(ref renderTicks,Stopwatch.GetTimestamp()-started);
                        return new RenderResult{Pixels=result,Preview=bytes};
                    }finally{Interlocked.Decrement(ref workerCount);}
                });
                work.ContinueWith(t=>{var ignored=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
                while(!work.IsCompleted){if(e.Closed||!EditorAllowed(p,e)||revision!=e.VisualRevision)cancel.Cancelled=true;yield return null;}
                if(cancel.Cancelled||e.Closed||!EditorAllowed(p,e)||revision!=e.VisualRevision)yield break;
                try
                {
                    var result=work.GetAwaiter().GetResult();if(result==null)throw new Exception("Render cancelled.");
                    if(target.tattooHeadCrc!=e.BaseHead||target.tattooBodyCrc!=e.BaseBody)throw new Exception("Tattoo changed during render. Preview again.");
                    ReplacePreview(e,result.Preview);e.PreviewHead=e.BaseHead;e.PreviewBody=e.BaseBody;e.PreviewSnapshot=true;e.StagePixels=result.Pixels;e.StageIsClear=clear;e.StageClear=visual==null&&clear&&r.X==0&&r.Y==0&&r.Width==w&&r.Height==h;
                    e.Message=clear?"Clear staged. Press Apply to commit.":"Preview ready. Press Apply to export the staged pixels.";completed=true;
                }catch(Exception ex){e.StagePixels=null;e.Message="Preview failed: "+ex.GetBaseException().Message;}
            }
            finally
            {
                e.Render=null;e.RenderJob=null;
                if(!e.Closed&&EditorAllowed(p,e))
                {
                    DrawEditor(p,e);
                    if(e.PendingRender){bool pc=e.PendingClear;e.PendingRender=false;QueuePreview(p,e,pc);}
                    else if(!completed&&revision!=e.VisualRevision)ScheduleVisualPreview(p,e);
                }
            }
        }
        private void ReplacePreview(Editor e,byte[] bytes)
        {
            if(e.PreviewCrc==FileStorage.ComputeCrc(bytes)&&e.PreviewCrc!=0)return;
            ReleasePreview(e);StoreEditorPreview(e,bytes);
        }
        // Managed PNG encoder: no Unity texture or GPU calls on worker threads.
        // Unity Color32 arrays are bottom-up. PNG scanlines are top-down.
        private static void Write32(Stream stream,uint n){stream.WriteByte((byte)(n>>24));stream.WriteByte((byte)(n>>16));stream.WriteByte((byte)(n>>8));stream.WriteByte((byte)n);}
        private static void PngChunk(Stream output,string type,byte[] data)
        {
            Write32(output,(uint)data.Length);byte[] name=System.Text.Encoding.ASCII.GetBytes(type);output.Write(name,0,4);output.Write(data,0,data.Length);
            uint crc=0xffffffffU;foreach(byte b in name)crc=CrcTable[(crc^b)&255]^(crc>>8);foreach(byte b in data)crc=CrcTable[(crc^b)&255]^(crc>>8);Write32(output,crc^0xffffffffU);
        }
        private static byte[] EncodeManagedPng(Color32[] pixels,int w,int h,Job cancel, bool optimal=false)
        {
            using(var idat=new MemoryStream())
            {
                idat.WriteByte(0x78);idat.WriteByte(0x01);uint adlerA=1,adlerB=0;
                using(var deflate=new DeflateStream(idat,optimal?System.IO.Compression.CompressionLevel.Optimal:System.IO.Compression.CompressionLevel.Fastest,true))
                {
                    var row=new byte[w*4+1];var up=new byte[w*4+1];var sub=new byte[w*4+1];var prev=new byte[w*4+1];var raw=new byte[w*4+1];
                    for(int y=h-1;y>=0;y--)
                    {
                        if(cancel.Cancelled)return null;
                        for(int x=0;x<w;x++){var c=pixels[y*w+x];int at=1+x*4;raw[at]=c.r;raw[at+1]=c.g;raw[at+2]=c.b;raw[at+3]=c.a;}
                        long cost0=0,cost1=0,cost2=0;row[0]=0;sub[0]=1;up[0]=2;
                        for(int i=1;i<raw.Length;i++)
                        {
                            byte b=raw[i];row[i]=b;sub[i]=unchecked((byte)(b-(i>4?raw[i-4]:0)));up[i]=unchecked((byte)(b-prev[i]));
                            cost0+=Math.Min((int)b,256-b);cost1+=Math.Min((int)sub[i],256-sub[i]);cost2+=Math.Min((int)up[i],256-up[i]);
                        }
                        byte[] best=cost1<cost0&&cost1<=cost2?sub:cost2<cost0?up:row;
                        deflate.Write(best,0,best.Length);
                        // Adler-32 modulo in bounded batches (NMAX=5552), rather than twice per byte.
                        for(int i=0;i<best.Length;){int end=Math.Min(i+5552,best.Length);while(i<end){adlerA+=best[i++];adlerB+=adlerA;}adlerA%=65521;adlerB%=65521;}
                        var swap=prev;prev=raw;raw=swap;
                    }
                }
                Write32(idat,(adlerB<<16)|adlerA);
                if(cancel.Cancelled)return null;
                using(var output=new MemoryStream())
                {
                    byte[] signature={137,80,78,71,13,10,26,10};output.Write(signature,0,8);
                    using(var header=new MemoryStream()){Write32(header,(uint)w);Write32(header,(uint)h);header.WriteByte(8);header.WriteByte(6);header.WriteByte(0);header.WriteByte(0);header.WriteByte(0);PngChunk(output,"IHDR",header.ToArray());}
                    PngChunk(output,"IDAT",idat.ToArray());PngChunk(output,"IEND",Empty);return output.ToArray();
                }
            }
        }
        private static Color32[] Composite(Color32[] dst,int w,int h,Region r,Color32[] src,int sw,int sh,int scale,int rot,int opacity,int ox,int oy,string mode,bool clear,Job cancel,bool flipX=false,bool flipY=false)
        {
            double sx=1,sy=1;
            if(!clear){sx=(double)r.Width/sw;sy=(double)r.Height/sh;if(mode!="stretch")sx=sy=mode=="crop"?Math.Max(sx,sy):Math.Min(sx,sy);sx*=scale/100.0;sy*=scale/100.0;}
            double a=rot*Math.PI/180,co=Math.Cos(a),si=Math.Sin(a),cx=r.X+r.Width*.5+ox,cy=r.Y+r.Height*.5+oy;int samples=clear?1:SampleCount(sx,sy);float op=opacity/100f;
            int left=r.X,top=r.Y,right=r.X+r.Width,bottom=r.Y+r.Height;
            if(!clear)
            {
                double halfW=sw*sx*.5,halfH=sh*sy*.5;
                double boundX=Math.Abs(co)*halfW+Math.Abs(si)*halfH+1;
                double boundY=Math.Abs(si)*halfW+Math.Abs(co)*halfH+1;
                left=Math.Max(left,(int)Math.Floor(cx-boundX));right=Math.Min(right,(int)Math.Ceiling(cx+boundX));
                top=Math.Max(top,(int)Math.Floor(cy-boundY));bottom=Math.Min(bottom,(int)Math.Ceiling(cy+boundY));
            }
            for(int y=top;y<bottom;y++)
            {
                if(cancel.Cancelled)return null;
                for(int x=left;x<right;x++)
                {
                    int at=(h-1-y)*w+x;if(clear){dst[at]=new Color32(0,0,0,0);continue;}
                    double dx=x+.5-cx,dy=y+.5-cy;
                    float sa=0,sr=0,sg=0,sb=0;
                    SampleTransform(src,sw,sh,co*dx+si*dy,-si*dx+co*dy,co,si,sx,sy,op,flipX,flipY,double.PositiveInfinity,samples,ref sa,ref sr,ref sg,ref sb);
                    if(sa<.001f)continue;var bg=dst[at];float ba=bg.a*(1-sa/255f),oa=sa+ba;
                    dst[at]=new Color32(ToByte((sr+ba*bg.r)/oa),ToByte((sg+ba*bg.g)/oa),ToByte((sb+ba*bg.b)/oa),ToByte(oa));
                }
            }return dst;
        }
        private void CommitEditor(BasePlayer p,Editor e)
        {
            if(!EditorReady(p,e))return;
            var target=EditTarget(e);
            if(!e.HasStage||e.RenderJob!=null||e.PendingRender||e.PreviewTimer!=null){e.Message="Render a current preview first.";return;}
            if(target.tattooHeadCrc!=e.BaseHead||target.tattooBodyCrc!=e.BaseBody){Invalidate(e);e.Message="Tattoo changed since preview. Render again.";return;}
            if(Volatile.Read(ref workerCount)>=workerLimit){e.ApplyQueued=true;e.Message="Apply queued.";return;}
            e.ApplyQueued=false;e.Busy=true;e.RenderJob=new Job();e.Message="Encoding final native texture...";
            try{e.Render=ServerMgr.Instance.StartCoroutine(CommitRoutine(p,e,e.RenderJob));}catch(Exception ex){e.Busy=false;e.RenderJob=null;e.Message=ex.Message;}
        }
        private void PollQueuedApplies()
        {
            if(stopping||Volatile.Read(ref workerCount)>=workerLimit)return;
            foreach(var e in new List<Editor>(editors.Values))
            {
                if(!e.ApplyQueued)continue;
                if(!EditorAllowed(e.Player,e)||!e.HasStage){e.ApplyQueued=false;continue;}
                if(e.Busy||e.RenderJob!=null)continue;
                if(!EditorReady(e.Player,e)){e.ApplyQueued=false;e.Message="Queued Apply cancelled: player or target is not ready.";DrawEditor(e.Player,e);continue;}
                e.ApplyQueued=false;CommitEditor(e.Player,e);DrawEditor(e.Player,e);
                if(Volatile.Read(ref workerCount)>=workerLimit)break;
            }
        }
        private IEnumerator CommitRoutine(BasePlayer p,Editor e,Job cancel)
        {
            try
            {
                int n=RegionIndex(e.Area),w=WidthFor(n),h=HeightFor(n);byte[] png=Empty;
                if(!e.StageClear)
                {
                    var pixels=e.StagePixels;Interlocked.Increment(ref workerCount);
                    var work=Task.Run(()=>{long started=Stopwatch.GetTimestamp();try{var pngBytes=EncodeManagedPng(pixels,w,h,cancel);if(pngBytes!=null&&pngBytes.Length>NativeLimit(n)&&!cancel.Cancelled)pngBytes=EncodeManagedPng(pixels,w,h,cancel,true);return pngBytes;}finally{Interlocked.Add(ref encodeTicks,Stopwatch.GetTimestamp()-started);Interlocked.Decrement(ref workerCount);}});
                    work.ContinueWith(t=>{var ignored=t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
                    while(!work.IsCompleted){if(e.Closed||!EditorAllowed(p,e))cancel.Cancelled=true;yield return null;}
                    if(cancel.Cancelled||e.Closed||!EditorAllowed(p,e))yield break;
                    string err=null;try{png=work.GetAwaiter().GetResult();}catch(Exception ex){err=ex.GetBaseException().Message;}
                    if(png==null||err!=null){e.Message="Export failed: "+(err??"cancelled");yield break;}
                }
                CommitBytes(p,e,n,png);
            }
            finally{e.Busy=false;e.Render=null;e.RenderJob=null;if(!e.Closed&&EditorAllowed(p,e))DrawEditor(p,e);}
        }
        private void CommitBytes(BasePlayer p,Editor e,int n,byte[] png)
        {
            var target=EditTarget(e);
            if(!EditorReady(p,e)||target.tattooHeadCrc!=e.BaseHead||target.tattooBodyCrc!=e.BaseBody){Invalidate(e);e.Message="Tattoo changed since preview. Render again.";return;}
            string reason;if(png.Length>0&&!ValidateNativePng(png,n,out reason)){e.Message="Output rejected: "+reason;return;}
            byte[] before;try{before=Existing(target,n);}catch(Exception ex){e.Message=ex.Message;return;}
            uint crc=png.Length==0?0U:FileStorage.ComputeCrc(png);if(crc==(n==0?target.tattooHeadCrc:target.tattooBodyCrc)){ResetDesign(e);e.Message="No change; design matches saved tattoo.";return;}
            if(e.HistoryHead!=target.tattooHeadCrc||e.HistoryBody!=target.tattooBodyCrc){e.Undo.Clear();e.Redo.Clear();}
            if(e.Remote)AdminApply(p,target,n==0?png:null,n==1?png:null,"visual-apply",e.BaseHead,e.BaseBody,e);
            else Apply(p,n==0?png:null,n==1?png:null);
            if((n==0?target.tattooHeadCrc:target.tattooBodyCrc)!=crc||(n==0?target.tattooBodyCrc!=e.BaseBody:target.tattooHeadCrc!=e.BaseHead)){e.Message="Apply not confirmed. Inspect tattoo.";return;}
            e.Undo.Add(new HistoryEntry{Region=n,Data=before});e.Redo.Clear();TrimHistory(e);
            e.HistoryHead=target.tattooHeadCrc;e.HistoryBody=target.tattooBodyCrc;ResetDesign(e);e.Message="Tattoo applied. Undo available.";
        }
        private void TrimHistory(Editor e)
        {
            long size=0;foreach(var h in e.Undo)size+=h.Data.Length;foreach(var h in e.Redo)size+=h.Data.Length;
            while(e.Undo.Count+e.Redo.Count>historyLimit||size>historyBudget)
            {var list=e.Undo.Count>0?e.Undo:e.Redo;if(list.Count==0)break;size-=list[0].Data.Length;list.RemoveAt(0);}
        }
        private void UndoEditor(BasePlayer p,Editor e,bool redo)
        {
            if(!EditorReady(p,e))return;
            var target=EditTarget(e);
            if(e.RenderJob!=null){e.Message="Wait for preview before changing history.";return;}
            var from=redo?e.Redo:e.Undo;var to=redo?e.Undo:e.Redo;
            if(from.Count==0){e.Message=redo?"No redo available.":"No undo available.";return;}
            if(target.tattooHeadCrc!=e.HistoryHead||target.tattooBodyCrc!=e.HistoryBody){e.Undo.Clear();e.Redo.Clear();e.Message="Tattoo changed externally. History cleared.";return;}
            var entry=from[from.Count-1];int n=entry.Region;byte[] before;try{before=Existing(target,n);}catch(Exception ex){e.Message=ex.Message;return;}
            uint expected=entry.Data.Length==0?0:FileStorage.ComputeCrc(entry.Data),other=n==0?target.tattooBodyCrc:target.tattooHeadCrc;
            if(e.Remote)AdminApply(p,target,n==0?entry.Data:null,n==1?entry.Data:null,redo?"visual-redo":"visual-undo",e.HistoryHead,e.HistoryBody,e);
            else Apply(p,n==0?entry.Data:null,n==1?entry.Data:null);
            if((n==0?target.tattooHeadCrc:target.tattooBodyCrc)==expected&&(n==0?target.tattooBodyCrc:target.tattooHeadCrc)==other)
            {from.RemoveAt(from.Count-1);to.Add(new HistoryEntry{Region=n,Data=before});TrimHistory(e);e.HistoryHead=target.tattooHeadCrc;e.HistoryBody=target.tattooBodyCrc;Invalidate(e);ReleasePreview(e);e.Message=redo?"Edit restored.":"Previous texture restored.";}else e.Message="History restore not confirmed.";
        }

        private static uint Read32(byte[] b, int i) { return ((uint)b[i] << 24) | ((uint)b[i + 1] << 16) | ((uint)b[i + 2] << 8) | b[i + 3]; }

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320U ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint Crc(byte[] data, int offset, int count)
        {
            uint crc = 0xffffffffU;
            int end = offset + count;
            for (int i = offset; i < end; i++) crc = CrcTable[(crc ^ data[i]) & 255] ^ (crc >> 8);
            return crc ^ 0xffffffffU;
        }

        private static void DisposeRequest(Job job)
        {
            UnityWebRequest req = job.Request;
            BoundedDownload handler = job.Handler;
            job.Request = null;
            job.Handler = null;
            bool attached = req != null && handler != null && req.downloadHandler == handler;
            if (req != null) { try { req.Dispose(); } catch { } }
            if (handler != null) { handler.ReleaseBuffer(); if (!attached) handler.Dispose(); }
        }

        private static void Cancel(Job job)
        {
            job.Cancelled = true;
            if (job.Request != null) try { job.Request.Abort(); } catch { }
        }

        private void OnPlayerDisconnected(BasePlayer p, string reason)
        {
            if (p == null) return;
            CloseModeration(p);
            foreach (var active in new List<Job>(jobs.Values)) if (active.Admin && active.Actor == p) Cancel(active);
            CloseTargetEditors(p);
            Job job;
            if (jobs.TryGetValue(p.userID, out job)) Cancel(job);
        }

        private void PruneCooldown()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var pair in new List<KeyValuePair<ulong, float>>(cooldown))
                if (!jobs.ContainsKey(pair.Key) && now - pair.Value >= settings.CooldownSeconds) cooldown.Remove(pair.Key);
        }

        private void Unload()
        {
            stopping = true;
            foreach(var session in new List<NativeSession>(nativeSessions.Values))
            {
                if(session.Remote)AuditResult(session.Actor,session.TargetId,"native-3d","plugin-unload close-requested");
                RequestNativeClose(session);
            }
            nativeSessions.Clear();
            foreach (var mod in new List<ModerationUi>(moderationUi.Values)) if (mod.Player != null) CloseModeration(mod.Player);
            moderationUi.Clear();
            foreach (var ed in new List<Editor>(editors.Values)) CloseEditorSession(ed);
            editors.Clear();modelCache.Clear();blankHead=null;blankBody=null;
            foreach (Job job in new List<Job>(jobs.Values))
            {
                Cancel(job);
                if (job.Routine != null && ServerMgr.Instance != null) ServerMgr.Instance.StopCoroutine(job.Routine);
                DisposeRequest(job);
            }
            jobs.Clear();
            cooldown.Clear();
        }
    }
}
