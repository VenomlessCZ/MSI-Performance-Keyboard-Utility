using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Diagnostics;
using System.Reflection;

[assembly: AssemblyProduct("MSI Performance Keyboard Utility")]
[assembly: AssemblyTitle("MSI Performance Keyboard Utility")]
[assembly: AssemblyVersion("1.0.7.0")]
[assembly: AssemblyFileVersion("1.0.7.0")]

namespace HotkeyManager {
    enum Profile { Balanced, Extreme, Silent, Unknown }
    sealed class State {
        public byte Shift, Power, Battery, Fan, Boost;
        public bool Stable;
        public bool BoostOn { get { return (Boost & 0x80) != 0; } }
        public HotkeyManager.Profile Profile {
            get {
                if (Shift == 0xC1 && Battery == 0) return HotkeyManager.Profile.Balanced;
                if (Shift == 0xC4 && Battery == 0) return HotkeyManager.Profile.Extreme;
                if (Shift == 0xC2 && Battery == 0x0F) return HotkeyManager.Profile.Silent;
                return HotkeyManager.Profile.Unknown;
            }
        }
        public string Describe() { return String.Format("D2={0:X2}  34={1:X2}  EB={2:X2}  D4={3:X2}  98={4:X2}", Shift,Power,Battery,Fan,Boost); }
        public bool Known { get { return Profile != HotkeyManager.Profile.Unknown && (Power == 0 || Power == 1) && (Fan == 0x0D || Fan == 0x1D); } }
        public bool SameProfile(State other) { return Shift==other.Shift && Battery==other.Battery; }
    }
    interface IEc : IDisposable { string Firmware(); byte Read(byte address); void Write(byte address, byte value); }
    sealed class WmiEc : IEc {
        readonly ManagementObject device;
        readonly ManagementClass package;
        readonly ManagementClass api;
        readonly InvokeMethodOptions options = new InvokeMethodOptions { Timeout = TimeSpan.FromSeconds(5) };
        public WmiEc(ManagementScope scope, string path) {
            device = new ManagementObject(scope, new ManagementPath(path), null);
            api = new ManagementClass(scope, new ManagementPath("MSI_ACPI"), null);
            package = new ManagementClass(scope, new ManagementPath("Package_32"), null);
        }
        byte[] Call(string method, byte address, byte value, bool buffer) {
            ManagementBaseObject input = null, result = null, data = null;
            ManagementObject payload = null;
            try {
                if (buffer) {
                    payload = package.CreateInstance();
                    byte[] bytes = new byte[32]; bytes[0] = address; bytes[1] = value;
                    payload["Bytes"] = bytes;
                    input = api.GetMethodParameters(method);
                    if (input == null) throw new InvalidOperationException(method + " has no input parameters.");
                    input["Data"] = payload;
                }
                result = device.InvokeMethod(method, input, options);
                if (result == null) throw new InvalidOperationException(method + " returned no result.");
                data = result["Data"] as ManagementBaseObject;
                byte[] output = data == null ? null : data["Bytes"] as byte[];
                if (output == null || output.Length != 32 || output[0] != 1)
                    throw new InvalidOperationException(method + " refused the request or returned an unexpected buffer.");
                return output;
            } finally {
                if (data != null) data.Dispose(); if (result != null) result.Dispose();
                if (input != null) input.Dispose(); if (payload != null) payload.Dispose();
            }
        }
        public string Firmware() {
            byte[] data;
            try { data = Call("Get_EC", 0, 0, true); }
            catch (Exception) { data = Call("Get_EC", 0, 0, false); }
            return Encoding.ASCII.GetString(data, 2, data.Length-2).Split('\0')[0].Trim();
        }
        public byte Read(byte address) { return Call("Get_Data", address, 0, true)[1]; }
        public void Write(byte address, byte value) { Call("Set_Data", address, value, true); }
        public void Dispose() { device.Dispose(); api.Dispose(); package.Dispose(); }
        public static WmiEc Find(Action<string> log) {
            ManagementScope scope = new ManagementScope(@"\\.\root\wmi"); scope.Connect();
            List<string> paths = new List<string>();
            using (var search = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSI_ACPI"), new EnumerationOptions { Timeout = TimeSpan.FromSeconds(6) }))
            using (var instances = search.Get()) {
                foreach (ManagementObject item in instances) { using(item) { paths.Add(item.Path.RelativePath); } }
            }
            if (paths.Count == 0) throw new InvalidOperationException("No MSI_ACPI WMI instance found. Check MSI Center / MSI NBFoundation Service installation.");
            List<WmiEc> matches = new List<WmiEc>();
            foreach (string path in paths) {
                WmiEc candidate = null;
                try {
                    candidate = new WmiEc(scope,path);
                    string fw = candidate.Firmware(); log("WMI " + path + " firmware raw: " + fw);
                    string normalized = Backend.NormalizeFirmware(fw);
                    if (normalized == null) throw new InvalidOperationException("Firmware is outside this version's supported family or its build timestamp is invalid.");
                    log("Firmware version accepted: " + normalized);
                    State s = Backend.ReadState(candidate);
                    log("Read-only EC probe: " + s.Describe());
                    if (!s.Known) log("Unrecognized state; diagnostics only.");
                    matches.Add(candidate); candidate = null;
                } catch (Exception e) { log("Probe rejected: " + e.Message); }
                finally { if (candidate != null) candidate.Dispose(); }
            }
            if (matches.Count == 1) return matches[0];
            foreach (WmiEc m in matches) m.Dispose();
            throw new InvalidOperationException(matches.Count == 0 ? "No compatible MSI WMI path was verified. See diagnostics." : "More than one compatible EC instance; hardware writes disabled to avoid ambiguity.");
        }
    }
    sealed class Backend : IDisposable {
        IEc ec;
        readonly Action<string> log;
        string firmware;
        Profile? restoreProfile;
        byte ownedBoost;
        public Profile? RestoreProfile { get { return restoreProfile; } }
        public string Model { get; private set; }
        public string Firmware { get { return NormalizeFirmware(firmware) ?? "Not verified"; } }
        public bool Ready { get { return ec != null; } }
        public Backend(Action<string> logger) { log=logger; }
        internal Backend(IEc fake, Action<string> logger) { ec=fake; log=logger; firmware=fake.Firmware(); Model="Test only"; }
        // Get_EC on the GP78 can concatenate MMddyyyyHH:mm:ss directly after the version.
        // Accept an exact family/version and an optional, strictly parsed build timestamp only.
        internal static string NormalizeFirmware(string raw) {
            Match m = Regex.Match((raw ?? "").Trim(), @"\A(?<version>17S1IMS1\.113)(?:[ \t]*(?<stamp>[0-9]{8}[ \t]?[0-9]{2}:[0-9]{2}:[0-9]{2}))?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!m.Success) return null;
            if (m.Groups["stamp"].Success) {
                DateTime stamp;
                string value = m.Groups["stamp"].Value.Replace(" ", "").Replace("\t", "");
                if (!DateTime.TryParseExact(value, "MMddyyyyHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp)) return null;
            }
            return m.Groups["version"].Value.ToUpperInvariant();
        }
        public static bool FirmwareAllowed(string fw) { return NormalizeFirmware(fw) != null; }
        static string ReadDmi(string query, string field) {
            using (var search = new ManagementObjectSearcher(query)) using (var result = search.Get()) {
                foreach (ManagementObject mo in result) using(mo) { return Convert.ToString(mo[field]); }
            }
            return "";
        }
        public State Connect() {
            Dispose();
            string vendor=ReadDmi("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer");
            Model=ReadDmi("SELECT Model FROM Win32_ComputerSystem", "Model");
            string board=ReadDmi("SELECT Product FROM Win32_BaseBoard", "Product");
            string bios=ReadDmi("SELECT SMBIOSBIOSVersion FROM Win32_BIOS", "SMBIOSBIOSVersion");
            log(String.Format("Hardware: {0} | {1} | board {2} | BIOS {3}", vendor,Model,board,bios));
            string[] processes = Process.GetProcesses().Select(p => { try { return p.ProcessName; } catch { return ""; } finally { p.Dispose(); } }).Where(n => n.IndexOf("MSI",StringComparison.OrdinalIgnoreCase)>=0 || n.IndexOf("NBFoundation",StringComparison.OrdinalIgnoreCase)>=0).Distinct().ToArray();
            log("MSI-related running processes: " + (processes.Length==0?"none detected":String.Join(", ",processes)));
            if (processes.Any(n => n.IndexOf("MSIHotkeyManager", StringComparison.OrdinalIgnoreCase)<0))
                log("MSI components detected. Services are not stopped or modified; avoid simultaneous scenario/fan changes in MSI Center or other tools.");
            if (!(vendor.IndexOf("Micro-Star",StringComparison.OrdinalIgnoreCase)>=0 || vendor.Equals("MSI",StringComparison.OrdinalIgnoreCase)) ||
                !Regex.IsMatch(Model ?? "", @"\bVector\s+GP78\s*HX\s*13VI\b", RegexOptions.IgnoreCase) ||
                !String.Equals(board.Trim(), "MS-17S1", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsupported hardware identity. Only Vector GP78 HX 13VI / MS-17S1 is enabled.");
            try {
                ec=WmiEc.Find(log); firmware=ec.Firmware();
                State confirmed = Check(true);
                log("Read-only diagnostics completed: " + Firmware + "; EC profile " + (confirmed.Stable?confirmed.Profile.ToString():"unverified") + ". No hardware writes performed during diagnostics.");
                return confirmed;
            }
            catch { Dispose(); throw; }
        }
        internal static State ReadState(IEc transport) {
            return new State { Shift=transport.Read(0xD2), Power=transport.Read(0x34), Battery=transport.Read(0xEB), Fan=transport.Read(0xD4), Boost=transport.Read(0x98) };
        }
        static bool CompatiblePair(State a, State b) {
            // 34 is variable even within a profile. D4 may briefly change; require
            // two consecutive known snapshots with consistent fan/boost/profile.
            return a.Known && b.Known && a.SameProfile(b) && a.Fan==b.Fan && a.Boost==b.Boost;
        }
        void ForgetRestore(string reason) {
            if (restoreProfile.HasValue) log("Automatic profile restoration cancelled: " + reason);
            restoreProfile=null;
        }
        void ObserveOwnership(State s) {
            if (restoreProfile.HasValue && (!s.Stable || s.Profile!=Profile.Extreme || !s.BoostOn || s.Boost!=ownedBoost))
                ForgetRestore("EC state changed outside the verified boost session.");
        }
        public State Check(bool diagnostics = false) {
            if (ec==null) throw new InvalidOperationException("Run diagnostics first.");
            string current=ec.Firmware();
            if (!FirmwareAllowed(current) || !String.Equals(current,firmware,StringComparison.Ordinal))
                throw new InvalidOperationException("EC firmware changed or could not be verified.");
            State previous=null, sample=null;
            // Bounded read-only settling; never retry a write.
            for(int i=0;i<5;i++) {
                if(i>0) Thread.Sleep(150);
                sample=ReadState(ec);
                if(diagnostics) log("Compatibility sample "+(i+1)+": "+sample.Describe());
                if(previous!=null && CompatiblePair(previous,sample)) { sample.Stable=true; return sample; }
                previous=sample;
            }
            if(diagnostics) return sample;
            throw new InvalidOperationException("Unknown or changing EC state after bounded read retries. No further writes. Set a manual scenario / Auto fans in MSI Center, then refresh.");
        }
        public State Refresh(bool diagnostics=false) {
            try {
                State s=Check(diagnostics);
                ObserveOwnership(s);
                if (restoreProfile.HasValue && Model!="Test only" && AiRunning()) ForgetRestore("MSI AI Engine detected.");
                return s;
            } catch { ForgetRestore("EC refresh failed."); throw; }
        }
        State Preflight(State displayed=null) {
            GuardWrites();
            State s=Check();
            ObserveOwnership(s);
            if(displayed!=null && (!s.SameProfile(displayed) || s.Boost!=displayed.Boost))
                throw new InvalidOperationException("EC changed since the displayed state. Refresh before making changes.");
            return s;
        }
        void WriteVerified(byte address, byte target, byte expected) {
            if (address!=0x98 && address!=0xD2 && address!=0xEB) throw new InvalidOperationException("Address is outside the permitted controls.");
            GuardWrites();
            string current=ec.Firmware();
            if(!FirmwareAllowed(current) || !String.Equals(current,firmware,StringComparison.Ordinal))
                throw new InvalidOperationException("EC firmware identity changed before write.");
            byte old=ec.Read(address);
            if (old!=expected) throw new InvalidOperationException("EC register changed during operation; stopping rather than overwriting another controller.");
            if (old==target) return;
            log(String.Format("Write {0:X2}: {1:X2} -> {2:X2}",address,old,target));
            ec.Write(address,target);
            for (int i=0;i<4;i++) {
                Thread.Sleep(150);
                byte actual=ec.Read(address);
                log(String.Format("Readback {0:X2} (sample {1}): {2:X2}",address,i+1,actual));
                if (actual==target) return;
                if (actual!=expected) break;
            }
            throw new InvalidOperationException("EC did not retain the requested value. No write retry; restore the desired scenario with MSI Center.");
        }
        public static bool AiRunning() {
            Process[] processes=Process.GetProcessesByName("MSI_AI_Engine");
            try { return processes.Length>0; } finally { foreach(var p in processes) p.Dispose(); }
        }
        void GuardWrites() {
            if (Model!="Test only" && AiRunning()) throw new InvalidOperationException("MSI AI Engine process detected. Select a manual scenario in MSI Center and refresh.");
        }
        State ChangeBoost(State expected, bool enable) {
            State before=Check();
            if(before.Profile!=Profile.Extreme || !before.SameProfile(expected) || before.Boost!=expected.Boost || before.BoostOn==enable)
                throw new InvalidOperationException("Cooler Boost preflight changed; no further writes.");
            byte target=(byte)(enable ? before.Boost | 0x80 : before.Boost & 0x7F);
            WriteVerified(0x98,target,before.Boost);
            State after=Check();
            if(after.Boost!=target || !after.SameProfile(before))
                throw new InvalidOperationException("Unexpected state after Cooler Boost change.");
            log("Cooler Boost "+(enable?"ON":"OFF")+" (verified EC readback)");
            return after;
        }
        public State ToggleBoost(State displayed=null) {
            string stage="preflight";
            try {
                State before=Preflight(displayed);
                if(!before.BoostOn) {
                    Profile previous=before.Profile;
                    stage="select Extreme Performance";
                    State extreme=before.Profile==Profile.Extreme?before:ApplyProfile(Profile.Extreme,before);
                    stage="enable Cooler Boost";
                    State boosted=ChangeBoost(extreme,true);
                    // Commit the restoration only after BOTH operations succeeded.
                    restoreProfile=previous; ownedBoost=boosted.Boost;
                    log("Boost session verified; previous EC profile: "+previous);
                    return boosted;
                }
                // An external Cooler Boost session can be turned off in Extreme,
                // but there is no trustworthy previous profile to restore.
                Profile? previousProfile=restoreProfile;
                stage="disable Cooler Boost";
                State off=ChangeBoost(before,false);
                restoreProfile=null;
                if(previousProfile.HasValue && previousProfile.Value!=Profile.Extreme) {
                    stage="restore "+previousProfile.Value;
                    State restored=ApplyProfile(previousProfile.Value,off);
                    log("Previous EC profile restored: "+restored.Profile);
                    return restored;
                }
                log(previousProfile.HasValue?"Previous profile was Extreme; no restoration write needed.":"Externally enabled boost; no previous profile to restore.");
                return off;
            } catch(Exception ex) {
                ForgetRestore("operation failed");
                throw new InvalidOperationException("Cooler Boost sequence stopped at: "+stage+". No automatic rollback or further writes. Refresh and restore the desired scenario in MSI Center if necessary. "+ex.Message,ex);
            }
        }
        internal static State Recipe(Profile profile) {
            switch(profile) {
                case Profile.Balanced: return new State { Shift=0xC1, Battery=0 };
                case Profile.Extreme: return new State { Shift=0xC4, Battery=0 };
                case Profile.Silent: return new State { Shift=0xC2, Battery=0x0F };
                default: throw new InvalidOperationException("Unsupported profile.");
            }
        }
        State ApplyProfile(Profile profile, State expected) {
            GuardWrites();
            State before=Check(), target=Recipe(profile);
            if(!before.SameProfile(expected) || before.Boost!=expected.Boost)
                throw new InvalidOperationException("EC profile changed during preflight.");
            if (before.BoostOn) throw new InvalidOperationException("Turn Cooler Boost off before changing performance profiles.");
            if (before.Profile==profile) { log("Profile already active: " + profile); return before; }
            // Preserve the v0.0.3 D2/EB recipe and write allowlist.
            WriteVerified(0xD2,target.Shift,before.Shift);
            // Give the EC time to update EB itself. Do not write EB if already correct.
            byte battery=ec.Read(0xEB);
            for(int i=0;i<3 && battery==before.Battery && battery!=target.Battery;i++) {
                Thread.Sleep(150); battery=ec.Read(0xEB);
            }
            if(ec.Read(0xD2)!=target.Shift || ec.Read(0x98)!=before.Boost)
                throw new InvalidOperationException("Profile or boost changed during transition; no further writes.");
            if(battery!=target.Battery) {
                byte fan=ec.Read(0xD4), power=ec.Read(0x34);
                if((fan!=0x0D && fan!=0x1D) || (power!=0 && power!=1)) throw new InvalidOperationException("Unknown fan/power state during transition.");
                if(battery!=before.Battery) throw new InvalidOperationException("Unexpected battery register during profile transition.");
                // Existing tested-baseline fallback, not an additional register.
                WriteVerified(0xEB,target.Battery,before.Battery);
            }
            State after=Check();
            if (!after.SameProfile(target) || after.Boost!=before.Boost) throw new InvalidOperationException("Profile readback did not match. Stop testing and restore your scenario in MSI Center.");
            log("EC profile readback (MSI Center sync unverified): " + profile + "; " + after.Describe()); return after;
        }
        public State SetProfile(Profile profile, State displayed=null) {
            State before=Preflight(displayed);
            return ApplyProfile(profile,before);
        }
        public State Cycle(State displayed=null) {
            State s=Preflight(displayed);
            Profile[] order={Profile.Extreme,Profile.Balanced,Profile.Silent};
            return ApplyProfile(order[(Array.IndexOf(order,s.Profile)+1)%order.Length],s);
        }
        public void CancelRestoration() { ForgetRestore("control operation failed or session state uncertain."); }
        public void Dispose() { ForgetRestore("connection closed"); if (ec!=null) ec.Dispose(); ec=null; firmware=null; }
    }
    sealed class MainWindow : Form {
        sealed class Intent {
            public Profile? Target; public bool? Boost;
            public Intent(Profile p){Target=p;} public Intent(bool b){Boost=b;}
        }
        sealed class Projection {
            public Profile Profile; public bool Boost; public Profile? Restore;
            public void Apply(Intent intent){
                if(intent.Boost.HasValue){bool b=intent.Boost.Value;if(b==Boost)return;
                    if(b){Restore=Profile;Profile=HotkeyManager.Profile.Extreme;}
                    else {Profile=Restore??HotkeyManager.Profile.Extreme;Restore=null;}Boost=b;
                }else if(!Boost && intent.Target.HasValue)Profile=intent.Target.Value;
            }
        }
        readonly List<Intent> intents=new List<Intent>();
        Intent activeIntent;
        Projection Project(){
            var p=new Projection{Profile=state==null?Profile.Unknown:state.Profile,Boost=state!=null && state.BoostOn,Restore=displayedRestore};
            if(activeIntent!=null)p.Apply(activeIntent);foreach(var i in intents)p.Apply(i);return p;
        }
        static void AddIntent(List<Intent> list,Intent intent){
            if(list.Count>0 && list[list.Count-1].Boost.HasValue==intent.Boost.HasValue)list[list.Count-1]=intent;
            else list.Add(intent);
        }
        internal static void TestQueue(){
            var p=new Projection{Profile=Profile.Balanced};
            var q=new List<Intent>();AddIntent(q,new Intent(Profile.Silent));AddIntent(q,new Intent(Profile.Extreme));AddIntent(q,new Intent(true));AddIntent(q,new Intent(false));AddIntent(q,new Intent(Profile.Silent));
            if(q.Count!=3)throw new Exception("Queue coalescing failed");
            foreach(var i in q)p.Apply(i);
            if(p.Boost || p.Profile!=Profile.Silent)throw new Exception("Queue projection failed");
            p.Apply(new Intent(true));p.Apply(new Intent(false));if(p.Boost || p.Profile!=Profile.Silent)throw new Exception("Boost restoration projection failed");
            p=new Projection{Profile=Profile.Balanced};var requestDuringBoost=new List<Intent>();
            p.Apply(new Intent(true));AddIntent(requestDuringBoost,new Intent(false));AddIntent(requestDuringBoost,new Intent(Profile.Silent));
            foreach(var pending in requestDuringBoost)p.Apply(pending);
            if(p.Boost || p.Profile!=Profile.Silent)throw new Exception("Profile request during boost must turn boost off and apply target");
            p.Apply(new Intent(true));p.Apply(new Intent(Profile.Balanced));if(!p.Boost || p.Profile!=Profile.Extreme)throw new Exception("Profile while boosted");
            var mock=new MockEc{AutoBattery=true};
            using(var backend=new Backend(mock,_=>{})){
                State verified=backend.Refresh(true);
                foreach(var i in new[]{new Intent(Profile.Silent),new Intent(true),new Intent(false),new Intent(Profile.Extreme)}){
                    verified=i.Boost.HasValue?backend.ToggleBoost(verified):backend.SetProfile(i.Target.Value,verified);
                    if(!verified.Stable || !verified.Known)throw new Exception("Queue lost verified state");
                }
                if(verified.Profile!=Profile.Extreme || verified.BoostOn || backend.RestoreProfile.HasValue)throw new Exception("Sequential queue regression");
            }
        }
        readonly Backend backend;
        readonly System.Windows.Forms.Timer poll=new System.Windows.Forms.Timer { Interval=4000 };
        readonly string logPath;
        readonly object logLock=new object();
        readonly Label hardware=new Label(), status=new Label(), current=new Label(), keysStatus=new Label();
        readonly Button refresh=new Button(), boost=new Button(), copy=new Button(), settingsButton=new Button();
        readonly Dictionary<Profile,Button> tiles=new Dictionary<Profile,Button>();
        readonly Panel settingsWindow=new Panel(), diagnosticsWindow=new Panel(), homePage=new Panel(), pageHost=new Panel();
        readonly Button homeNav=new Button(), diagNav=new Button();

        bool editingSettings;
        int modifier=0xA3, profileKey=0x28, boostModifier=0xA3, boostKey=0x26;
        int recording=-1, heldModifier;
        readonly int[] draft=new int[4];
        readonly Button[] recordButtons={new Button(),new Button()};
        string appearance="System"; bool dark;
        readonly System.Windows.Forms.Timer themeTimer=new System.Windows.Forms.Timer{Interval=1000};
        string shortcutPath;
        int startupDelay=10;
        readonly Label startupStatus=new Label();
        readonly CheckBox arm=new CheckBox(), hotkeys=new CheckBox(), indicatorBox=new CheckBox();
        readonly ProfileIndicator indicator=new ProfileIndicator();
        string indicatorPath;
        bool selectionChanged;
        readonly TextBox details=new TextBox();
        readonly NotifyIcon tray=new NotifyIcon();
        bool exitRequested, closeAfterWork;
        IntPtr hook;
        HookProc hookProc;
        readonly HashSet<int> swallowed=new HashSet<int>();
        Profile? selection;
        bool? boostSelection;
        static readonly Profile[] selectionOrder={Profile.Extreme,Profile.Balanced,Profile.Silent};
        readonly System.Windows.Forms.Timer selectionWatch=new System.Windows.Forms.Timer{Interval=150};
        bool hookFailed;
        delegate IntPtr HookProc(int code,IntPtr wp,IntPtr lp);
        [DllImport("user32.dll",SetLastError=true)] static extern IntPtr SetWindowsHookEx(int id,HookProc proc,IntPtr module,uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr handle);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr handle,int code,IntPtr wp,IntPtr lp);
        [DllImport("kernel32.dll",CharSet=CharSet.Auto)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        State state;
        Profile? displayedRestore;
        bool busy, polling, closing, failed, confirming;
        bool startup=true; bool aiDetected;
        Action pending;
        readonly Overlay overlay=new Overlay();

        public MainWindow(bool startHidden) {
            logPath=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MSIHotkeyManager","diagnostics.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath));
            indicatorPath=Path.Combine(Path.GetDirectoryName(logPath),"indicator.enabled");
            shortcutPath=Path.Combine(Path.GetDirectoryName(logPath),"shortcuts.txt"); LoadShortcuts();
            if(File.Exists(logPath) && new FileInfo(logPath).Length>1024*1024) { string previous=logPath+".previous"; if(File.Exists(previous)) File.Delete(previous); File.Move(logPath,previous); }
            backend=new Backend(Log);
            Text="MSI Performance Keyboard Utility  |  1.0.7"; StartPosition=FormStartPosition.CenterScreen;
            ClientSize=new Size(600,680); AutoScaleMode=AutoScaleMode.Font; var usable=Screen.FromPoint(new Point(0,0)).WorkingArea; int windowHeight=Math.Min(680,Math.Max(450,usable.Height-48)); MinimumSize=new Size(560,Math.Min(560,windowHeight)); ClientSize=new Size(600,windowHeight);
            Font=new Font("Segoe UI",10f); BackColor=Color.FromArgb(245,246,248);
            var root=Layout(8,18,new[]{38,38,28,112,32,55,44});
            var shell=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Padding=new Padding(8)};
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute,42));shell.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            var tabs=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1};
            foreach(var button in new[]{homeNav,diagNav,settingsButton}){tabs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));ButtonStyle(button);tabs.Controls.Add(button);}
            homeNav.Text="Home";diagNav.Text="Diagnostics";settingsButton.Text="Settings";
            shell.Controls.Add(tabs,0,0);pageHost.Dock=DockStyle.Fill;shell.Controls.Add(pageHost,0,1);Controls.Add(shell);
            foreach(var page in new[]{homePage,diagnosticsWindow,settingsWindow}){page.Dock=DockStyle.Fill;pageHost.Controls.Add(page);page.Hide();}
            homePage.Controls.Add(root);homePage.Show();
            homeNav.Click+=(a,b)=>ShowPage(homePage);diagNav.Click+=(a,b)=>ShowPage(diagnosticsWindow);
            settingsButton.Click+=(a,b)=>ShowPage(settingsWindow);

            var title=new Label {Text="MSI Performance Keyboard Utility",Font=new Font("Segoe UI Semibold",16f),Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft};
            root.Controls.Add(title,0,0);
            status.Text="Checking hardware..."; status.Dock=DockStyle.Fill; status.AutoEllipsis=true; status.TextAlign=ContentAlignment.MiddleLeft;
            root.Controls.Add(status,0,1);
            root.Controls.Add(new Label{Text="Performance profile",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",11f)},0,2);
            var tileRow=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Margin=new Padding(0)};
            for(int i=0;i<3;i++){tileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/3));Profile p=selectionOrder[i];var tile=new Button{Dock=DockStyle.Fill,Text=NameOf(p),TextImageRelation=TextImageRelation.ImageAboveText,FlatStyle=FlatStyle.Flat,BackColor=Color.White,ForeColor=Color.FromArgb(40,45,53),Margin=new Padding(3),AccessibleName=NameOf(p)};tile.FlatAppearance.BorderColor=Color.FromArgb(210,215,223);tile.Image=Overlay.SymbolImage(i);tiles[p]=tile;tile.Click+=(sender,args)=>Submit(new Intent(p));tileRow.Controls.Add(tile,i,0);}
            root.Controls.Add(tileRow,0,3);
            current.Text="EC profile: Not verified";current.Dock=DockStyle.Fill;current.TextAlign=ContentAlignment.MiddleLeft;root.Controls.Add(current,0,4);
            var fanRow=Row();fanRow.Controls.Add(new Label{Text="Cooler Boost",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Font=new Font("Segoe UI Semibold",11f)},0,0);boost.Text="Unavailable";ButtonStyle(boost);fanRow.Controls.Add(boost,1,0);root.Controls.Add(fanRow,0,5);
            var hideButton=new Button{Text="Hide to tray"};ButtonStyle(hideButton);root.Controls.Add(hideButton,0,6);
            var diag=Layout(3,14,new[]{54});diag.RowStyles.Clear();diag.RowStyles.Add(new RowStyle(SizeType.Absolute,54));diag.RowStyles.Add(new RowStyle(SizeType.Percent,100));diag.RowStyles.Add(new RowStyle(SizeType.Absolute,44));diagnosticsWindow.Controls.Add(diag);
            hardware.Dock=DockStyle.Fill;hardware.Text="Checking hardware and EC firmware...";diag.Controls.Add(hardware,0,0);
            var diagButtons=Row();refresh.Text="Refresh / diagnose";copy.Text="Copy log";ButtonStyle(refresh);ButtonStyle(copy);diagButtons.Controls.Add(refresh,0,0);diagButtons.Controls.Add(copy,1,0);diag.Controls.Add(diagButtons,0,2);
            settingsWindow.AutoScroll=true;settingsWindow.Padding=new Padding(0);
            var settings=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,ColumnCount=1,RowCount=18,Padding=new Padding(16,12,16,14),Margin=new Padding(0)};
            settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            int[] settingHeights={34,34,34,40,28,8,34,34,44,44,40,28,8,34,42,42,42,16};
            foreach(int height in settingHeights)settings.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            settingsWindow.Controls.Add(settings);
            settings.Controls.Add(new Label{Text="General",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",12f)},0,0);
            arm.Text="Enable hardware controls (this session)";arm.Dock=DockStyle.Fill;settings.Controls.Add(arm,0,1);
            hotkeys.Text="Enable global shortcuts";hotkeys.Dock=DockStyle.Fill;hotkeys.Checked=ReadSetting("hotkeys.enabled","1")!="0";settings.Controls.Add(hotkeys,0,7);
            settings.Controls.Add(SectionDivider(),0,5);
            settings.Controls.Add(new Label{Text="Keyboard shortcuts",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",12f)},0,6);
            settings.Controls.Add(SectionDivider(),0,12);
            settings.Controls.Add(new Label{Text="Appearance and indicator",Dock=DockStyle.Fill,Font=new Font("Segoe UI Semibold",12f)},0,13);
            var startupBox=new CheckBox { Text="Run at Windows sign-in (start in tray)", Dock=DockStyle.Fill, AutoSize=true };
            settings.Controls.Add(startupBox,0,2);
            startupDelay=Math.Max(0,Math.Min(120,ReadIntSetting("startup.delay",10))); startupBox.Checked=StartupTask.Exists();startupBox.Margin=new Padding(0);
            var delayBox=new NumericUpDown{Minimum=0,Maximum=120,Value=startupDelay,Width=70,Height=28,Anchor=AnchorStyles.Left};var repair=new Button{Text="Repair startup",Width=112,Height=30,Anchor=AnchorStyles.Left};ButtonStyle(repair); var delayRow=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1,Margin=new Padding(0)}; delayRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,142));delayRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,78));delayRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,120)); delayRow.Controls.Add(new Label{Text="Startup delay (seconds)",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Margin=new Padding(0)},0,0);delayRow.Controls.Add(delayBox,1,0);delayRow.Controls.Add(repair,2,0);settings.Controls.Add(delayRow,0,3);
            startupStatus.Dock=DockStyle.Fill;startupStatus.AutoEllipsis=true;settings.Controls.Add(startupStatus,0,4);
            Action startupCheck=()=>{startupStatus.Text=!startupBox.Checked?"Startup disabled":StartupTask.Matches(startupDelay)?"Startup registered and verified":"Startup registration needs repair";};
            Action repairStartup=()=>{try{StartupTask.Set(startupBox.Checked,startupDelay);startupCheck();Log(startupStatus.Text);}catch(Exception ex){startupStatus.Text="Startup repair failed";Log(ex.Message);MessageBox.Show(this,ex.Message,"Startup");}};
            repair.Click+=(sender,args)=>repairStartup();delayBox.ValueChanged+=(sender,args)=>{startupDelay=(int)delayBox.Value;WriteSetting("startup.delay",startupDelay.ToString());if(startupBox.Checked)repairStartup();};
            startupCheck();
            bool startupUpdating=false;
            startupBox.CheckedChanged+=(sender,args)=>{
                if(startupUpdating)return;
                try { StartupTask.Set(startupBox.Checked,startupDelay); startupCheck(); }
                catch(Exception ex) { MessageBox.Show(this,ex.Message,"Windows startup",MessageBoxButtons.OK,MessageBoxIcon.Error); startupUpdating=true;startupBox.Checked=StartupTask.Exists();startupUpdating=false; }
            };
            indicatorBox.Text="Show performance indicator";
            indicatorBox.Dock=DockStyle.Fill; indicatorBox.AutoSize=true;
            var indicatorRow=Row(); indicatorRow.Controls.Add(indicatorBox,0,0);
            var sizeBox=new NumericUpDown { Minimum=4, Maximum=20, Value=9, Dock=DockStyle.Fill };
            string sizePath=indicatorPath+".size";
            try { int n; if(File.Exists(sizePath) && int.TryParse(File.ReadAllText(sizePath),out n))sizeBox.Value=Math.Max(4,Math.Min(20,n)); } catch {}
            var sizePanel=new FlowLayoutPanel { Dock=DockStyle.Fill, WrapContents=false,FlowDirection=FlowDirection.LeftToRight,Padding=new Padding(8,0,0,0),Margin=new Padding(0) };
            sizePanel.Controls.Add(new Label {Text="Size (px)",AutoSize=true,Margin=new Padding(0,5,8,0)});sizeBox.Width=58;sizeBox.Height=28;sizeBox.Margin=new Padding(0,2,0,0);sizePanel.Controls.Add(sizeBox);
            indicatorRow.Controls.Add(sizePanel,1,0);settings.Controls.Add(indicatorRow,0,15);
            indicator.SetSizeDip((int)sizeBox.Value);
            sizeBox.ValueChanged+=(sender,args)=>{indicator.SetSizeDip((int)sizeBox.Value);try{File.WriteAllText(sizePath,sizeBox.Value.ToString());}catch(Exception ex){Log("Indicator size setting: "+ex.Message);}};
            try { indicatorBox.Checked=!File.Exists(indicatorPath) || File.ReadAllText(indicatorPath).Trim()!="0"; }
            catch { indicatorBox.Checked=true; }
            indicatorBox.CheckedChanged+=(sender,args)=>{
                try { File.WriteAllText(indicatorPath,indicatorBox.Checked?"1":"0"); }
                catch(Exception ex) { Log("Indicator setting could not be saved: "+ex.Message); }
                UpdateIndicator();
            };
            details.Multiline=true; details.ReadOnly=true;details.ScrollBars=ScrollBars.Vertical;details.WordWrap=true;details.Dock=DockStyle.Fill;details.Margin=new Padding(0,8,0,0);details.BackColor=Color.White;details.Font=new Font("Consolas",8.5f); diag.Controls.Add(details,0,1);
            AddShortcutSettings(settings);
            var position=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};position.Items.AddRange(new[]{"Top right","Top left"});position.SelectedIndex=ReadSetting("indicator.position","right")=="left"?1:0;
            indicator.SetPosition(position.SelectedIndex==1);
            position.SelectedIndexChanged+=(a,b)=>{indicator.SetPosition(position.SelectedIndex==1);WriteSetting("indicator.position",position.SelectedIndex==1?"left":"right");};
            var positionRow=Row();positionRow.Controls.Add(new Label{Text="Indicator position",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,0);positionRow.Controls.Add(position,1,0);positionRow.Margin=new Padding(0);settings.Controls.Add(positionRow,0,16);
            appearance=ReadSetting("appearance","System");if(!new[]{"System","Light","Dark"}.Contains(appearance))appearance="System";
            var theme=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};theme.Items.AddRange(new[]{"System","Light","Dark"});theme.SelectedItem=appearance;
            var themeRow=Row();themeRow.Margin=new Padding(0);themeRow.Controls.Add(new Label{Text="Appearance",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,Margin=new Padding(0)},0,0);themeRow.Controls.Add(theme,1,0);settings.Controls.Add(themeRow,0,14);
            theme.SelectedIndexChanged+=(a,b)=>{appearance=(string)theme.SelectedItem;WriteSetting("appearance",appearance);ApplyTheme(true);};
            themeTimer.Tick+=(a,b)=>ApplyTheme(false);themeTimer.Start();ApplyTheme(true);
            Deactivate+=(a,b)=>StopRecording();

            Icon=System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); tray.Icon=Icon; tray.Text="MSI Performance Keyboard Utility";
            var menu=new ContextMenuStrip(); menu.Items.Add("Open",null,(sender,args)=>RestoreWindow()); menu.Items.Add("Exit",null,(sender,args)=>{exitRequested=true;Close();}); tray.ContextMenuStrip=menu;
            tray.MouseClick+=(sender,args)=>{if(args.Button==MouseButtons.Left)RestoreWindow();}; tray.DoubleClick+=(sender,args)=>RestoreWindow(); hideButton.Click+=(sender,args)=>HideToTray();
            refresh.Click+=(s,e)=>{bool reconnect=failed || !backend.Ready; if(polling){if(pending!=null)return;pending=()=>Run("Diagnostics",()=>reconnect?backend.Connect():backend.Refresh(true),true);return;} Run("Diagnostics",()=>reconnect?backend.Connect():backend.Refresh(true),true);};
            poll.Tick+=(s,e)=>{if(!busy && !polling && !confirming && !closing && !failed && backend.Ready)Run("Refresh",()=>backend.Refresh(),false,true);};
            boost.Click+=(s,e)=>{if(CanWrite)Submit(new Intent(!Project().Boost));};
            arm.CheckedChanged+=(s,e)=>{if(!arm.Checked){intents.Clear();CancelSelection();}UpdateUi();};
            hotkeys.CheckedChanged+=(s,e)=>{if(!hotkeys.Checked)CancelSelection();WriteSetting("hotkeys.enabled",hotkeys.Checked?"1":"0");UpdateUi();};
            copy.Click+=(s,e)=>{ try { string t; lock(logLock) t=File.ReadAllText(logPath); Clipboard.SetText(t); hardware.Text="Diagnostic log copied to clipboard."; } catch(Exception ex) { hardware.Text=ex.Message; } };
            Shown+=(s,e)=>{ Log("=== MSI Performance Keyboard Utility 1.0.7 ==="); if(startupBox.Checked && !startHidden && !StartupTask.Matches(startupDelay)) {try{StartupTask.Set(true,startupDelay);startupCheck();Log("Startup task repaired.");}catch(Exception ex){Log("Startup task repair failed: "+ex.Message);startupCheck();}} Log(startHidden?"Launched through Windows startup task":"Launched manually"); if(startHidden)HideToTray(); Run("Diagnostics",()=>startHidden?ConnectWithRetry():backend.Connect(),true); };
            FormClosing+=(s,e)=>{
                if(!exitRequested && e.CloseReason==CloseReason.UserClosing && arm.Checked){
                    CancelSelection();confirming=true; var choice=MessageBox.Show(this,"Hardware control is enabled.\n\nYes: Hide to system tray and keep shortcuts active.\nNo: Exit completely and stop shortcuts.\nCancel: Keep window open.\n\nExiting does not change the current fan/profile setting.","MSI Performance Keyboard Utility",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question);confirming=false;
                    if(choice==DialogResult.Yes){e.Cancel=true;HideToTray();return;} if(choice==DialogResult.Cancel){e.Cancel=true;return;} exitRequested=true;
                }
                if(busy || polling){e.Cancel=true;closeAfterWork=true;pending=null;intents.Clear();poll.Stop();status.Text="Exiting after active operation...";return;}
                closing=true;selectionWatch.Stop();selectionWatch.Dispose();poll.Stop();poll.Dispose();RemoveHook();tray.Visible=false;tray.ContextMenuStrip.Dispose();tray.Dispose();overlay.Dispose();indicator.Dispose();themeTimer.Stop();themeTimer.Dispose();foreach(var tile in tiles.Values)if(tile.Image!=null)tile.Image.Dispose();backend.Dispose();
            };
            selectionWatch.Tick+=(s,e)=>{if(heldModifier!=0 && GetAsyncKeyState(heldModifier)>=0){heldModifier=0;CancelSelection();}};
            selectionWatch.Start();
            UpdateUi();
        }
        static TableLayoutPanel Layout(int rows,int pad,int[] heights) {
            var result=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(pad),ColumnCount=1,RowCount=rows};result.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            foreach(int h in heights)result.RowStyles.Add(new RowStyle(SizeType.Absolute,h));result.RowStyles.Add(new RowStyle(SizeType.Percent,100));return result;
        }
        void ShowPage(Panel page){
            StopRecording(); foreach(var p in new[]{homePage,diagnosticsWindow,settingsWindow})p.Visible=p==page;page.BringToFront();
            editingSettings=page==settingsWindow;CancelSelection();UpdateUi();
        }
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int value,int size);
        bool SystemDark(){try{using(var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))return key!=null && Convert.ToInt32(key.GetValue("AppsUseLightTheme",1))==0;}catch{return false;}}
        void ApplyTheme(bool force){
            bool next=appearance=="Dark" || (appearance=="System" && SystemDark());if(!force && dark==next)return;dark=next;
            PaintTheme(this);foreach(var p in tiles){var old=p.Value.Image;p.Value.Image=Overlay.SymbolImage(Array.IndexOf(selectionOrder,p.Key),dark?Color.White:Color.FromArgb(50,62,78));if(old!=null)old.Dispose();}
            try{int d=dark?1:0;if(DwmSetWindowAttribute(Handle,20,ref d,4)!=0)DwmSetWindowAttribute(Handle,19,ref d,4);}catch{}
            if(backend!=null)UpdateUi();
        }
        void PaintTheme(Control c){
            Color bg=dark?Color.FromArgb(28,30,35):Color.FromArgb(245,246,248), surface=dark?Color.FromArgb(43,46,54):Color.White;
            c.ForeColor=dark?Color.FromArgb(237,239,244):Color.FromArgb(40,45,53);c.BackColor=(c.Tag is string && (string)c.Tag=="section-divider")?(dark?Color.FromArgb(78,84,96):Color.FromArgb(190,196,205)):((c is Button || c is TextBox || c is ComboBox || c is NumericUpDown)?surface:bg);
            var button=c as Button;if(button!=null){button.UseVisualStyleBackColor=false;button.FlatStyle=FlatStyle.Flat;button.FlatAppearance.BorderColor=dark?Color.FromArgb(81,87,100):Color.FromArgb(210,215,223);}
            var combo=c as ComboBox;
            if(combo!=null){combo.FlatStyle=FlatStyle.Flat;combo.BackColor=surface;combo.ForeColor=dark?Color.FromArgb(237,239,244):Color.FromArgb(40,45,53);if(combo.DrawMode!=DrawMode.OwnerDrawFixed){combo.DrawMode=DrawMode.OwnerDrawFixed;combo.ItemHeight=22;combo.DrawItem+=DrawComboItem;}combo.Invalidate();}
            var numeric=c as NumericUpDown;if(numeric!=null){numeric.BackColor=surface;numeric.ForeColor=dark?Color.FromArgb(237,239,244):Color.FromArgb(40,45,53);}
            foreach(Control child in c.Controls)PaintTheme(child);
        }
        void DrawComboItem(object sender,DrawItemEventArgs e){
            var combo=(ComboBox)sender;bool selected=(e.State&DrawItemState.Selected)!=0;
            Color back=selected?(dark?Color.FromArgb(0,96,170):SystemColors.Highlight):(dark?Color.FromArgb(43,46,54):Color.White);
            Color fore=selected?Color.White:(dark?Color.FromArgb(237,239,244):Color.FromArgb(40,45,53));
            using(var brush=new SolidBrush(back))e.Graphics.FillRectangle(brush,e.Bounds);
            string text=e.Index>=0?combo.Items[e.Index].ToString():combo.Text;
            TextRenderer.DrawText(e.Graphics,text,combo.Font,e.Bounds,fore,TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis);
            if((e.State&DrawItemState.Focus)!=0)e.DrawFocusRectangle();
        }
        static Panel SectionDivider(){return new Panel{Dock=DockStyle.Fill,Height=1,Margin=new Padding(0,3,0,3),BackColor=Color.FromArgb(100,110,125),Tag="section-divider"};}
        string ReadSetting(string name,string fallback){try{string p=Path.Combine(Path.GetDirectoryName(logPath),name);return File.Exists(p)?File.ReadAllText(p).Trim():fallback;}catch{return fallback;}}
        int ReadIntSetting(string name,int fallback){int n;return int.TryParse(ReadSetting(name,""),out n)?n:fallback;}
        void WriteSetting(string name,string value){try{File.WriteAllText(Path.Combine(Path.GetDirectoryName(logPath),name),value);}catch(Exception ex){Log("Setting not saved: "+ex.Message);}}
        static readonly int[] modifierKeys={0xA3,0xA2,0xA1,0xA0,0xA5,0xA4};
        static readonly string[] modifierNames={"Right Ctrl","Left Ctrl","Right Shift","Left Shift","Right Alt","Left Alt"};
        static bool ValidKey(int k){return (k>=0x25 && k<=0x28)||(k>=0x41 && k<=0x5A)||(k>=0x30 && k<=0x39)||(k>=0x70 && k<=0x7B)||(k>=0x21 && k<=0x24)||(k>=0x2D && k<=0x2E);}
        internal static bool ValidMapping(int m,int p,int bm,int b){return ((m==0 && p==0)||(modifierKeys.Contains(m)&&ValidKey(p))) && ((bm==0 && b==0)||(modifierKeys.Contains(bm)&&ValidKey(b))) && (m==0 || bm==0 || m!=bm || p!=b);}
        void LoadShortcuts(){
            try{var v=File.ReadAllText(shortcutPath+".v2").Split(',').Select(int.Parse).ToArray();if(v.Length==4 && ValidMapping(v[0],v[1],v[2],v[3])){modifier=v[0];profileKey=v[1];boostModifier=v[2];boostKey=v[3];return;}}catch{}
            try{var v=File.ReadAllText(shortcutPath).Split(',').Select(int.Parse).ToArray();if(v.Length==6 && ValidMapping(v[0],v[1],v[0],v[2])){modifier=boostModifier=v[0];profileKey=v[1];boostKey=v[2];}}catch{}
        }
        static string BindingName(int m,int k){return m==0?"Disabled":modifierNames[Array.IndexOf(modifierKeys,m)]+" + "+((Keys)k).ToString();}
        void UpdateRecordButtons(){for(int i=0;i<2;i++)recordButtons[i].Text=recording==i?"Press modifier + key (Esc cancels)":BindingName(draft[i*2],draft[i*2+1]);}
        void StopRecording(){recording=-1;UpdateRecordButtons();}
        void AddShortcutSettings(TableLayoutPanel layout){
            draft[0]=modifier;draft[1]=profileKey;draft[2]=boostModifier;draft[3]=boostKey;
            for(int i=0;i<2;i++){int index=i;var line=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=3,RowCount=1};line.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,125));line.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));line.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,75));
                line.Controls.Add(new Label{Text=i==0?"Profile selector":"Cooler Boost",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft},0,0);ButtonStyle(recordButtons[i]);line.Controls.Add(recordButtons[i],1,0);
                var disable=new Button{Text="Disable"};ButtonStyle(disable);line.Controls.Add(disable,2,0);
                recordButtons[i].Click+=(a,b)=>{CancelSelection();recording=index;heldModifier=0;EnableHook();if(hook==IntPtr.Zero)recording=-1;UpdateRecordButtons();};
                disable.Click+=(a,b)=>{StopRecording();draft[index*2]=draft[index*2+1]=0;UpdateRecordButtons();};line.Margin=new Padding(0);layout.Controls.Add(line,0,8+i);}
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.LeftToRight,WrapContents=false,Margin=new Padding(0),Padding=Padding.Empty};var save=new Button{Text="Apply shortcuts",AutoSize=true,Height=30,Margin=new Padding(0,0,8,0)};var reset=new Button{Text="Restore defaults",AutoSize=true,Height=30,Margin=new Padding(0)};buttons.Controls.Add(save);buttons.Controls.Add(reset);layout.Controls.Add(buttons,0,10);
            keysStatus.Dock=DockStyle.Fill;layout.Controls.Add(keysStatus,0,11);
            reset.Click+=(a,b)=>{StopRecording();draft[0]=draft[2]=0xA3;draft[1]=0x28;draft[3]=0x26;UpdateRecordButtons();};
            save.Click+=(a,b)=>{StopRecording();if(!ValidMapping(draft[0],draft[1],draft[2],draft[3])){MessageBox.Show(this,"Select different shortcuts for each action.","Shortcut conflict");return;}modifier=draft[0];profileKey=draft[1];boostModifier=draft[2];boostKey=draft[3];WriteSetting("shortcuts.txt.v2",String.Join(",",draft));Log("Shortcut settings saved.");UpdateUi();};
            UpdateRecordButtons();
        }
        static int NormalizeModifier(int vk,int flags,int scan){if(vk==0x11)return (flags&1)!=0?0xA3:0xA2;if(vk==0x12)return (flags&1)!=0?0xA5:0xA4;if(vk==0x10)return scan==0x36?0xA1:0xA0;return vk;}
        bool OtherModifiersUp(int modifier){foreach(int key in modifierKeys)if(key!=modifier && GetAsyncKeyState(key)<0)return false;return GetAsyncKeyState(0x5B)>=0 && GetAsyncKeyState(0x5C)>=0;}
        State ConnectWithRetry(){for(int attempt=1;attempt<=3;attempt++){try{Log("Startup read-only initialization attempt "+attempt+"/3");State result=backend.Connect();if(result.Known && result.Stable || attempt==3)return result;}catch(Exception ex){Log("Startup initialization attempt failed: "+ex.Message);if(attempt==3)throw;}Thread.Sleep(5000);}throw new InvalidOperationException("Startup diagnostics failed.");}
        static TableLayoutPanel Row() { var row=new TableLayoutPanel{ Dock=DockStyle.Fill,ColumnCount=2, Margin=new Padding(0) };row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,160));return row; }
        static void ButtonStyle(Button b) { b.Dock=DockStyle.Fill;b.Margin=new Padding(3,4,0,4);b.FlatStyle=FlatStyle.System; }
        static string NameOf(Profile p) { switch(p) { case Profile.Extreme:return "Extreme Performance";case Profile.Silent:return "ECO-Silent";case Profile.Balanced:return "Balanced";default:return "Unrecognized"; } }
        sealed class ProfileItem { public Profile Value; public ProfileItem(Profile p){Value=p;}public override string ToString(){return NameOf(Value);} }
        void Log(string message) {
            string line=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  "+message;
            lock(logLock) { File.AppendAllText(logPath,line+Environment.NewLine,Encoding.UTF8); }
            if(closing || IsDisposed || !IsHandleCreated)return;
            try { if(InvokeRequired) BeginInvoke(new Action(()=>AppendLog(line)));else AppendLog(line); }catch(InvalidOperationException){}
        }
        void AppendLog(string line) { if(!closing && !IsDisposed) { details.AppendText(line+Environment.NewLine); if(details.TextLength>24000) details.Text=details.Text.Substring(details.TextLength-20000); details.SelectionStart=details.TextLength;details.ScrollToCaret(); } }
        bool CanPreview { get {return !editingSettings && !closing && !closeAfterWork && !confirming && !failed && state!=null && state.Known && state.Stable && !aiDetected && arm.Checked && hotkeys.Checked;} }
        bool CanWrite { get {return !closing && !closeAfterWork && !confirming && !failed && state!=null && state.Known && state.Stable && !aiDetected && arm.Checked;} }
        async void Run(string label,Func<State> operation,bool diagnostics,bool periodic=false) {
            if(busy || polling || confirming || closing)return;
            State prior=state;
            bool autoArm=diagnostics && startup;
            if(diagnostics)startup=false;
            busy=!periodic;polling=periodic;poll.Stop();
            if(diagnostics){intents.Clear();failed=false;arm.Checked=false;state=null;}
            if(!periodic){if(diagnostics)CancelSelection();status.Text=label+" in progress...";UpdateUi();}
            try {
                State next=await Task.Run(operation);
                state=next; failed=false;activeIntent=null;
                bool changed=prior!=null && (!prior.SameProfile(next) || prior.Boost!=next.Boost);
                bool ai=Backend.AiRunning();aiDetected=ai;
                if(!next.Stable || !next.Known || ai || (periodic && changed)) {
                    intents.Clear();CancelSelection();arm.Checked=false;
                    if(periodic && changed) { backend.CancelRestoration(); Log("External profile/boost change detected; controls disarmed."); }
                }
                if(autoArm && next.Stable && next.Known && !ai && !closeAfterWork) {arm.Checked=true;Log("Startup compatibility checks passed; hardware controls enabled automatically.");}
                status.Text=ai?"AI process detected; controls locked":!next.Stable?"Unstable or unknown EC state; read-only":arm.Checked?"EC readback verified; controls enabled":"EC detected; read-only until enabled";
                if(!periodic || prior==null || changed || prior.Stable!=next.Stable) Log("Status: " + next.Describe());
                hardware.Text=(backend.Model??"MSI Vector GP78 HX")+"\nEC firmware: "+backend.Firmware;
                displayedRestore=backend.RestoreProfile;
                if(!periodic && !diagnostics && !selection.HasValue && !boostSelection.HasValue && intents.Count==0) {if(next.Known && next.Stable && !ai){if(label.StartsWith("Cooler Boost"))overlay.BoostPreview(next.BoostOn,true);else overlay.ProfilePreview(NameOf(next.Profile),true);}else overlay.Failure("State not verified");}

            } catch(Exception ex) {
                backend.CancelRestoration();intents.Clear();activeIntent=null;CancelSelection();displayedRestore=null;state=null;failed=true;arm.Checked=false;UpdateIndicator();
                hardware.Text=(backend.Model??"Hardware not identified")+"\nEC firmware: "+backend.Firmware;
                status.Text="Stopped: see diagnostic log";Log(label+" FAILED: "+ex.ToString());
                if(!diagnostics && !periodic)overlay.Failure("Control stopped - check log");
                if(!diagnostics && !periodic && !Visible){tray.BalloonTipTitle="MSI control stopped";tray.BalloonTipText="Open the app and check diagnostics. Controls disabled.";tray.ShowBalloonTip(3000);}
                if(!diagnostics && !periodic && Visible) MessageBox.Show(this,ex.Message+"\n\nControls are disabled until you refresh diagnostics and re-enable them. If a change was partially applied, restore the scenario in MSI Center.","Control stopped",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            } finally {busy=false;polling=false;activeIntent=null;UpdateUi();if(closeAfterWork){exitRequested=true;BeginInvoke(new Action(Close));}else{if(!closing)poll.Start(); Action queued=pending;pending=null;if(queued!=null && !closing)queued();else if(!closing)Pump();}}
        }
        void Submit(Intent intent){
            if(!CanWrite || pending!=null){overlay.CancelPreview();return;}
            var projected=Project();
            // A profile request during Cooler Boost becomes an ordered shutdown,
            // restoration and profile request. Never write profile registers with boost active.
            if(intent.Target.HasValue && projected.Boost){
                bool alreadyOff=intents.Any(x=>x.Boost.HasValue && !x.Boost.Value);
                int needed=alreadyOff?1:2;
                if(intents.Count+needed>8){overlay.Failure("Too many pending changes");return;}
                if(!alreadyOff)AddIntent(intents,new Intent(false));
            }
            if(intents.Count>=8 && intents[intents.Count-1].Boost.HasValue!=intent.Boost.HasValue){overlay.Failure("Too many pending changes");return;}
            AddIntent(intents,intent);if(intent.Boost.HasValue)overlay.BoostPreview(intent.Boost.Value,false);else overlay.ProfilePreview(NameOf(intent.Target.Value),false);
            UpdateUi();Pump();
        }
        void Pump(){
            if(busy || polling || confirming || closing || closeAfterWork || pending!=null)return;
            if(!CanWrite){intents.Clear();return;}
            while(intents.Count>0){
                var intent=intents[0];intents.RemoveAt(0);State expected=state;
                if(intent.Boost.HasValue && intent.Boost.Value==expected.BoostOn || intent.Target.HasValue && !expected.BoostOn && intent.Target.Value==expected.Profile){
                    if(intents.Count==0 && !selection.HasValue && !boostSelection.HasValue){if(intent.Boost.HasValue)overlay.BoostPreview(expected.BoostOn,true);else overlay.ProfilePreview(NameOf(expected.Profile),true);}continue;}
                if(intent.Target.HasValue && expected.BoostOn){intents.Clear();overlay.Failure("Turn off Cooler Boost first");return;}
                activeIntent=intent;
                if(intent.Boost.HasValue)Run("Cooler Boost",()=>backend.ToggleBoost(expected),false);
                else Run("Selected profile",()=>backend.SetProfile(intent.Target.Value,expected),false);return;
            }
            UpdateUi();
        }
        void UpdateIndicator() {
            bool verified=indicatorBox.Checked && !closing && !failed && state!=null && state.Known && state.Stable && !aiDetected;
            // The profile selector never changes this value; only verified EC readback does.
            indicator.SetProfile(verified?state.Profile:Profile.Unknown);
        }
        void UpdateUi() {
            UpdateIndicator();
            arm.Enabled=!busy && !failed && state!=null && state.Known && state.Stable && !aiDetected;
            var projected=Project();boost.Enabled=CanWrite && (!projected.Boost || projected.Profile==Profile.Extreme);
            foreach(var pair in tiles){bool active=state!=null && state.Known && state.Stable && state.Profile==pair.Key;pair.Value.Enabled=CanWrite;pair.Value.FlatAppearance.BorderSize=active?2:1;pair.Value.FlatAppearance.BorderColor=active?ProfileIndicator.ProfileColor(pair.Key):(dark?Color.FromArgb(81,87,100):Color.FromArgb(210,215,223));pair.Value.BackColor=active?(dark?Color.FromArgb(55,66,80):Color.FromArgb(233,239,248)):(dark?Color.FromArgb(43,46,54):Color.White);}
            refresh.Enabled=!busy && intents.Count==0;
            boost.Text=state==null || !state.Stable?"Unavailable":(projected.Boost?"ON - turn off":"OFF - turn on");
            Profile? restore=displayedRestore;
            current.Text="EC profile: "+(state==null?"Not verified":(state.Stable?NameOf(state.Profile):"Unverified"))+(state!=null && state.BoostOn?(restore.HasValue?"  (returns to "+NameOf(restore.Value)+")":"  (turn off boost to switch)"):"");
            if((CanPreview && (modifier!=0 || boostModifier!=0)) || recording>=0 || swallowed.Count>0)EnableHook();else RemoveHook();
            foreach(var pair in new[]{new KeyValuePair<Panel,Button>(homePage,homeNav),new KeyValuePair<Panel,Button>(diagnosticsWindow,diagNav),new KeyValuePair<Panel,Button>(settingsWindow,settingsButton)}){pair.Value.FlatAppearance.BorderSize=pair.Key.Visible?2:1;pair.Value.FlatAppearance.BorderColor=pair.Key.Visible?ProfileIndicator.ProfileColor(Profile.Balanced):(dark?Color.FromArgb(81,87,100):Color.FromArgb(210,215,223));}
            keysStatus.Text=editingSettings?"Changes apply when you leave Settings.":hook!=IntPtr.Zero?"Custom shortcuts active":"Shortcuts inactive";
        }
        void HideToTray(){ShowPage(homePage);tray.Visible=true;Hide();}
        void RestoreWindow(){Show();WindowState=FormWindowState.Normal;Activate();tray.Visible=false;}
        void EnableHook(){if(hook!=IntPtr.Zero || hookFailed)return;hookProc=KeyboardHook;heldModifier=0;hook=SetWindowsHookEx(13,hookProc,GetModuleHandle(null),0);if(hook==IntPtr.Zero){hookFailed=true;Log("Keyboard hook failed: "+Marshal.GetLastWin32Error());}}
        void RemoveHook(){CancelSelection();if(hook!=IntPtr.Zero){UnhookWindowsHookEx(hook);hook=IntPtr.Zero;}heldModifier=0;swallowed.Clear();hookFailed=false;}
        IntPtr KeyboardHook(int code,IntPtr wp,IntPtr lp){
            if(code>=0){int vk=Marshal.ReadInt32(lp), flags=Marshal.ReadInt32(lp,8);bool up=(flags&128)!=0;
                if((flags&16)==0){
                    if(swallowed.Contains(vk)){if(up)swallowed.Remove(vk);return new IntPtr(1);}
                    int key=NormalizeModifier(vk,flags,Marshal.ReadInt32(lp,4));
                    if(recording>=0 && editingSettings && Visible){
                        if(!up && vk==0x1B){swallowed.Add(vk);BeginInvoke(new Action(StopRecording));return new IntPtr(1);}
                        if(!up && ValidKey(vk)){var mods=modifierKeys.Where(m=>GetAsyncKeyState(m)<0).ToArray();if(mods.Length==1 && OtherModifiersUp(mods[0])){int index=recording;int m=mods[0];swallowed.Add(vk);BeginInvoke(new Action(()=>{if(recording!=index)return;draft[index*2]=m;draft[index*2+1]=vk;StopRecording();}));return new IntPtr(1);}}
                    }else if(CanPreview){
                        if(modifierKeys.Contains(key) || key==0x5B || key==0x5C){
                            if(up && heldModifier==key){heldModifier=0;BeginInvoke(new Action(CommitSelection));}
                            else if(!up && key!=heldModifier){
                                if(heldModifier!=0){heldModifier=0;BeginInvoke(new Action(CancelSelection));}
                                else if((key==modifier || key==boostModifier) && OtherModifiersUp(key)){heldModifier=key;int held=key;BeginInvoke(new Action(()=>BeginSelection(held)));}
                            }
                        }else if(!up && heldModifier!=0 && GetAsyncKeyState(heldModifier)<0 && OtherModifiersUp(heldModifier)){
                            bool isBoost=heldModifier==boostModifier && vk==boostKey;
                            bool isProfile=heldModifier==modifier && vk==profileKey;
                            if(isBoost || isProfile){swallowed.Add(vk);BeginInvoke(new Action(()=>{if(!CanPreview)return;if(isBoost)AdvanceBoostSelection();else AdvanceSelection();}));return new IntPtr(1);}else {heldModifier=0;BeginInvoke(new Action(CancelSelection));}
                        }
                    }
                }
            }return CallNextHookEx(hook,code,wp,lp);
        }
        void BeginSelection(int held){
            if(!CanPreview)return;var p=Project();selectionChanged=false;boostSelection=null;selection=null;
            if(held==boostModifier && held!=modifier){boostSelection=p.Boost;overlay.BoostPreview(p.Boost,false);}
            else {selection=p.Profile;overlay.ProfilePreview(NameOf(p.Profile),false);}
        }
        void CancelSelection(){if(!selection.HasValue && !boostSelection.HasValue)return;selection=null;boostSelection=null;overlay.CancelPreview();}
        void AdvanceBoostSelection(){
            if(!CanPreview)return;selection=null;boostSelection=!(boostSelection??Project().Boost);selectionChanged=true;overlay.BoostPreview(boostSelection.Value,false);
        }
        void AdvanceSelection(){
            if(!CanPreview)return;boostSelection=null;
            int i=(Array.IndexOf(selectionOrder,selection??Project().Profile)+1)%selectionOrder.Length;
            selection=selectionOrder[i];selectionChanged=true;overlay.ProfilePreview(NameOf(selection.Value),false);
        }
        void CommitSelection(){
            var b=boostSelection;var p=selection;boostSelection=null;selection=null;
            if(!CanPreview){overlay.CancelPreview();return;}
            if(b.HasValue){if(selectionChanged)Submit(new Intent(b.Value));else overlay.BoostPreview(b.Value,true);}
            else if(p.HasValue){if(selectionChanged)Submit(new Intent(p.Value));else overlay.ProfilePreview(NameOf(p.Value),true);}
        }
    }
    // Independent, non-interactive indicator. No EC access or hardware writes.
    sealed class ProfileIndicator : Form {
        int DotDip=9; const int MarginDip=0;
        bool topLeft;
        public void SetPosition(bool left){if(left==topLeft)return;topLeft=left;regionSize=0;RefreshPlacement();}
        public void SetSizeDip(int value){DotDip=Math.Max(4,Math.Min(20,value));RefreshPlacement();}
        readonly System.Windows.Forms.Timer placementTimer=new System.Windows.Forms.Timer { Interval=1000 };
        Profile profile=Profile.Unknown;
        bool unavailable;
        int regionSize, regionHeight;
        [StructLayout(LayoutKind.Sequential)] struct NativePoint { public int X,Y; }
        [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left,Top,Right,Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int Size; public NativeRect Bounds,Work; public int Flags; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(NativePoint point,uint flags);
        [DllImport("user32.dll",CharSet=CharSet.Auto)] static extern bool GetMonitorInfo(IntPtr monitor,ref MonitorInfo info);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll",SetLastError=true)] static extern bool SetWindowPos(IntPtr hwnd,IntPtr after,int x,int y,int cx,int cy,uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int value,int size);
        [DllImport("gdi32.dll")] static extern IntPtr CreatePolygonRgn(NativePoint[] points,int count,int mode);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr hwnd,IntPtr region,bool redraw);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);
        // Keep the existing main window and selector in their original DPI context.
        static IntPtr EnterDpiContext() {
            try { return SetThreadDpiAwarenessContext(new IntPtr(-4)); }
            catch(EntryPointNotFoundException) { return IntPtr.Zero; }
        }
        static void LeaveDpiContext(IntPtr previous) {
            if(previous!=IntPtr.Zero)SetThreadDpiAwarenessContext(previous);
        }
        public ProfileIndicator() {
            AutoScaleMode=AutoScaleMode.None; FormBorderStyle=FormBorderStyle.None;
            ShowInTaskbar=false; TopMost=true; StartPosition=FormStartPosition.Manual;
            DoubleBuffered=true; ClientSize=new Size(DotDip,DotDip);
            // Layered + transparent allows mouse input to pass through to other processes.
            TransparencyKey=Color.Magenta;
            placementTimer.Tick+=(s,e)=>RefreshPlacement();
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams {
            get { var cp=base.CreateParams; cp.ExStyle|=0x08000000|0x80|0x20; return cp; }
        }
        protected override void WndProc(ref Message m) {
            if(m.Msg==0x84){m.Result=new IntPtr(-1);return;}
            if(m.Msg==0x21){m.Result=new IntPtr(3);return;}
            base.WndProc(ref m);
        }
        static int Scaled(int dip,uint dpi) { return Math.Max(1,(int)Math.Round(dip*dpi/96.0)); }
        public static Color ProfileColor(Profile p) {
            switch(p) {
                case Profile.Extreme:return Color.FromArgb(255,32,59);
                case Profile.Balanced:return Color.FromArgb(0,140,255);
                case Profile.Silent:return Color.FromArgb(0,220,101);
                default:return Color.Transparent;
            }
        }
        public void SetProfile(Profile next) {
            if(unavailable || IsDisposed)return;
            if(next==Profile.Unknown) { profile=next;placementTimer.Stop();if(Visible)Hide();return; }
            if(next!=profile){profile=next;BackColor=ProfileColor(next);Invalidate();}
            if(!Visible)RefreshPlacement();
            if(!unavailable && !placementTimer.Enabled)placementTimer.Start();
        }
        internal static int EdgeBleed(bool adjacent,uint dpi){return adjacent?0:Math.Max(2,Scaled(2,dpi));}
        bool HasAdjacentMonitor(NativeRect own,NativePoint probe,int side){
            IntPtr next=MonitorFromPoint(probe,0);
            if(next==IntPtr.Zero)return false;
            var info=new MonitorInfo{Size=Marshal.SizeOf(typeof(MonitorInfo))};
            if(!GetMonitorInfo(next,ref info))return false;
            var r=info.Bounds;
            if(side==0)return r.Right==own.Left && r.Top<own.Bottom && r.Bottom>own.Top;
            if(side==1)return r.Left==own.Right && r.Top<own.Bottom && r.Bottom>own.Top;
            return r.Bottom==own.Top && r.Left<own.Right && r.Right>own.Left;
        }
        void RefreshPlacement() {
            if(profile==Profile.Unknown || unavailable || IsDisposed)return;
            IntPtr previous=IntPtr.Zero;
            try {
                previous=EnterDpiContext();
                var monitor=MonitorFromPoint(new NativePoint(),1); // (0,0) is primary
                var info=new MonitorInfo { Size=Marshal.SizeOf(typeof(MonitorInfo)) };
                if(monitor==IntPtr.Zero || !GetMonitorInfo(monitor,ref info)) { if(Visible)Hide();return; }
                var b=info.Bounds;
                // Create the handle in its own DPI context, on the primary display.
                if(!IsHandleCreated) Location=new Point(topLeft?b.Left+MarginDip:b.Right-MarginDip-DotDip,b.Top+MarginDip);
                IntPtr hwnd=Handle;
                uint dpi=96;
                try { uint value=GetDpiForWindow(hwnd); if(value!=0)dpi=value; }
                catch(EntryPointNotFoundException) { }
                // If the primary display changed, move immediately and re-read its DPI.
                for(int pass=0;pass<2;pass++) {
                    int size=Scaled(DotDip,dpi), margin=Scaled(MarginDip,dpi);
                    int bleed=EdgeBleed(false,dpi);
                    bool neighborTop=HasAdjacentMonitor(b,new NativePoint{X=b.Left+(b.Right-b.Left)/2,Y=b.Top-1},2);
                    bool neighborSide=topLeft
                        ? HasAdjacentMonitor(b,new NativePoint{X=b.Left-1,Y=b.Top+(b.Bottom-b.Top)/2},0)
                        : HasAdjacentMonitor(b,new NativePoint{X=b.Right,Y=b.Top+(b.Bottom-b.Top)/2},1);
                    // Extend beyond an outer edge so the clipped triangle is pixel-flush.
                    // Never extend across an edge shared with another display.
                    int sideBleed=neighborSide?0:bleed, topBleed=neighborTop?0:bleed;
                    int width=size+sideBleed, height=size+topBleed;
                    int x=topLeft?b.Left+margin-sideBleed:b.Right-margin-size;
                    int y=b.Top+margin-topBleed;
                    if(!Visible)Show();
                    int noRound=1;try{DwmSetWindowAttribute(hwnd,33,ref noRound,4);}catch(EntryPointNotFoundException){}
                    if(!SetWindowPos(hwnd,new IntPtr(-1),x,y,width,height,0x0010|0x0200))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    if(regionSize!=width || regionHeight!=height){var shape=CreatePolygonRgn(topLeft?new[]{new NativePoint{X=0,Y=0},new NativePoint{X=width,Y=0},new NativePoint{X=0,Y=height}}:new[]{new NativePoint{X=0,Y=0},new NativePoint{X=width,Y=0},new NativePoint{X=width,Y=height}},3,1);if(shape==IntPtr.Zero)throw new InvalidOperationException("Could not create corner shape");if(SetWindowRgn(hwnd,shape,true)==0){DeleteObject(shape);throw new InvalidOperationException("Could not apply corner shape");}regionSize=width;regionHeight=height;}
                    uint updated=dpi;
                    try { uint value=GetDpiForWindow(hwnd);if(value!=0)updated=value; }
                    catch(EntryPointNotFoundException) { }
                    if(updated==dpi)break;
                    dpi=updated;
                }
                if(!Visible)Show();
            } catch(Exception ex) {
                unavailable=true;placementTimer.Stop();Hide();
                Debug.WriteLine("Performance indicator unavailable: "+ex.Message);
            } finally { LeaveDpiContext(previous); }
        }
        protected override void Dispose(bool disposing) {
            if(disposing)placementTimer.Dispose();
            base.Dispose(disposing);
        }
    }
    sealed class Overlay : Form {
        readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=40};
        readonly string[] names={"Extreme Performance","Balanced","ECO-Silent"};
        int ticks, kind; string selected="Balanced", error=""; bool boost;
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        public Overlay(){FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;StartPosition=FormStartPosition.Manual;BackColor=Color.FromArgb(32,35,44);DoubleBuffered=true;
            timer.Tick+=(a,b)=>{ticks++;if(ticks>=50){timer.Stop();Hide();}else if(ticks>37)Opacity=(50-ticks)/13.0;};}
        protected override bool ShowWithoutActivation {get{return true;}}
        protected override CreateParams CreateParams {get{var cp=base.CreateParams;cp.ExStyle|=0x08000000|0x80|0x20;return cp;}}
        protected override void WndProc(ref Message m){if(m.Msg==0x84){m.Result=new IntPtr(-1);return;}base.WndProc(ref m);}
        void Present(bool complete){timer.Stop();ClientSize=kind==0?new Size(570,144):new Size(260,144);using(var path=Rounded(new Rectangle(0,0,Width,Height),12)){var previous=Region;Region=new Region(path);if(previous!=null)previous.Dispose();}var area=Screen.FromHandle(GetForegroundWindow()).WorkingArea;Location=new Point(area.Left+(area.Width-Width)/2,area.Top+30);ticks=0;Opacity=1;Show();Invalidate();Update();if(complete)timer.Start();}
        public void Preview(string left,string center,string right){ProfilePreview(center,false);}
        public void ProfilePreview(string profile,bool complete){kind=0;selected=profile;Present(complete);}
        public void BoostPreview(bool value,bool complete){kind=1;boost=value;Present(complete);}
        public void CancelPreview(){timer.Stop();Hide();}
        public void Failure(string message){kind=2;error=message;Present(true);}
        protected override void OnPaint(PaintEventArgs e){base.OnPaint(e);var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
            if(kind==0){for(int i=0;i<3;i++){bool active=names[i]==selected;var r=new Rectangle(8+i*186,8,182,128);Tile(g,r,active);Color c=active?Color.White:Color.FromArgb(105,114,126);DrawSymbol(g,i,r.X+91,49,c);TextAt(g,names[i],r.X,94,r.Width,c,10);}}
            else if(kind==1){var r=new Rectangle(8,8,244,128);Tile(g,r,boost);Color c=boost?Color.White:Color.FromArgb(115,124,136);DrawSymbol(g,3,130,44,c);TextAt(g,"Cooler Boost",8,83,244,c,11);TextAt(g,boost?"ON":"OFF",8,108,244,c,12);}
            else {TextAt(g,"Change not confirmed",0,38,Width,Color.White,12);TextAt(g,error,0,80,Width,Color.White,9);}}
        static GraphicsPath Rounded(Rectangle r,int radius){var path=new GraphicsPath();int d=radius*2;path.AddArc(r.X,r.Y,d,d,180,90);path.AddArc(r.Right-d,r.Y,d,d,270,90);path.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);path.AddArc(r.X,r.Bottom-d,d,d,90,90);path.CloseFigure();return path;}
        static void Tile(Graphics g,Rectangle r,bool active){using(var path=Rounded(r,8)){using(var b=new SolidBrush(Color.FromArgb(37,41,52)))g.FillPath(b,path);if(active)using(var p=new Pen(Color.White,1.5f))g.DrawPath(p,path);}}
        static void TextAt(Graphics g,string t,int x,int y,int w,Color c,float size){using(var f=new Font("Segoe UI",size))using(var b=new SolidBrush(c))using(var fmt=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})g.DrawString(t,f,b,new RectangleF(x,y,w,24),fmt);}
        public static Bitmap SymbolImage(int index){return SymbolImage(index,Color.FromArgb(50,62,78));}
        public static Bitmap SymbolImage(int index,Color color){var bmp=new Bitmap(68,62);using(var g=Graphics.FromImage(bmp)){g.SmoothingMode=SmoothingMode.AntiAlias;DrawSymbol(g,index,34,30,color);}return bmp;}
        static void DrawSymbol(Graphics g,int kind,int x,int y,Color c){var old=g.Save();g.TranslateTransform(x,y);using(var p=new Pen(c,2.4f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round}){
            if(kind==0){g.DrawArc(p,-27,-27,54,54,135,270);for(int i=0;i<5;i++){double a=(135+i*67.5)*Math.PI/180;g.DrawLine(p,(float)(22*Math.Cos(a)),(float)(22*Math.Sin(a)),(float)(17*Math.Cos(a)),(float)(17*Math.Sin(a)));}g.DrawLine(p,0,0,-12,-12);g.DrawEllipse(p,-3,-3,6,6);}
            else if(kind==1){g.DrawLine(p,0,-22,0,25);g.DrawLine(p,-12,25,12,25);g.DrawLine(p,-25,-19,25,-19);g.DrawEllipse(p,-4,-23,8,8);foreach(int a in new[]{-19,19}){g.DrawLines(p,new[]{new Point(a,-14),new Point(a-10,6),new Point(a+10,6),new Point(a,-14)});g.DrawArc(p,a-10,-4,20,20,0,180);}}
            else if(kind==2){for(int i=0;i<3;i++){var st=g.Save();g.RotateTransform(i*120);g.DrawBezier(p,-19,-4,-27,-20,-12,-30,1,-29);g.DrawBezier(p,1,-29,4,-17,-3,-7,-15,-7);g.DrawBezier(p,-23,1,-20,-11,-14,-16,-7,-20);g.Restore(st);}}
            else {for(int i=0;i<6;i++){var st=g.Save();g.RotateTransform(i*60);g.DrawLine(p,0,0,0,-29);g.DrawLine(p,0,-17,-9,-23);g.DrawLine(p,0,-17,9,-23);g.Restore(st);}}}g.Restore(old);}
        protected override void Dispose(bool disposing){if(disposing)timer.Dispose();base.Dispose(disposing);}
    }
    static class StartupTask {
        static string Sid { get { return WindowsIdentity.GetCurrent().User.Value; } }
        static string TaskName { get { return "MSI Performance Keyboard Utility - " + Sid; } }
        static string Escape(string value) { return System.Security.SecurityElement.Escape(value); }
        static int Run(string arguments) {
            using(var process=Process.Start(new ProcessStartInfo { FileName=Path.Combine(Environment.SystemDirectory,"schtasks.exe"), Arguments=arguments, UseShellExecute=false, CreateNoWindow=true })) {
                if(!process.WaitForExit(15000)) { process.Kill(); throw new InvalidOperationException("Windows Task Scheduler timed out."); }
                return process.ExitCode;
            }
        }
        public static bool Matches(int delaySeconds) {
            try {
                var psi=new ProcessStartInfo {FileName=Path.Combine(Environment.SystemDirectory,"schtasks.exe"),Arguments="/Query /TN \""+TaskName+"\" /XML",UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
                using(var p=Process.Start(psi)){var read=p.StandardOutput.ReadToEndAsync();if(!p.WaitForExit(15000)){p.Kill();return false;}if(p.ExitCode!=0)return false;string content=read.GetAwaiter().GetResult().Replace("\0","").Trim().TrimStart('\uFEFF');var xml=new System.Xml.XmlDocument();xml.XmlResolver=null;xml.LoadXml(content);var ns=new System.Xml.XmlNamespaceManager(xml.NameTable);ns.AddNamespace("t","http://schemas.microsoft.com/windows/2004/02/mit/task");Func<string,string> get=path=>{var n=xml.SelectSingleNode(path,ns);return n==null?"":n.InnerText;};string delay=get("//t:LogonTrigger/t:Delay");return String.Equals(get("//t:Exec/t:Command"),Application.ExecutablePath,StringComparison.OrdinalIgnoreCase) && get("//t:Exec/t:Arguments")=="--startup" && get("//t:RunLevel")=="HighestAvailable" && get("//t:Settings/t:Enabled")!="false" && get("//t:LogonTrigger/t:Enabled")!="false" && get("//t:Settings/t:ExecutionTimeLimit")=="PT0S" && (delay==""?delaySeconds==0:System.Xml.XmlConvert.ToTimeSpan(delay).TotalSeconds==delaySeconds);}
            }catch{return false;}
        }
        public static bool Exists() { try { return Run("/Query /TN \""+TaskName+"\"")==0; } catch { return false; } }
        public static void Set(bool enabled,int delaySeconds) {
            string name="\""+TaskName+"\"";
            if(!enabled) { if(Exists() && Run("/Delete /TN "+name+" /F")!=0)throw new InvalidOperationException("Could not remove startup task."); return; }
            string xml="<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><Triggers><LogonTrigger><Enabled>true</Enabled><UserId>"+Sid+"</UserId><Delay>PT"+delaySeconds+"S</Delay></LogonTrigger></Triggers><Principals><Principal id=\"Author\"><UserId>"+Sid+"</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals><Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled></Settings><Actions Context=\"Author\"><Exec><Command>"+Escape(Application.ExecutablePath)+"</Command><Arguments>--startup</Arguments><WorkingDirectory>"+Escape(Path.GetDirectoryName(Application.ExecutablePath))+"</WorkingDirectory></Exec></Actions></Task>";
            string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString()+".xml");
            try { File.WriteAllText(path,xml,Encoding.Unicode); if(Run("/Create /TN "+name+" /XML \""+path+"\" /F")!=0)throw new InvalidOperationException("Could not register startup task. Administrator access is required."); if(!Matches(delaySeconds))throw new InvalidOperationException("Startup task was registered but could not be verified."); }
            finally { if(File.Exists(path))File.Delete(path); }
        }
    }
    static class Program {
        [STAThread] static void Main(string[] args) {
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            if(args.Contains("--ci-self-test")){try{SelfTest.Run();Environment.ExitCode=0;}catch(Exception ex){Console.Error.WriteLine(ex.ToString());Environment.ExitCode=1;}return;}
            if(args.Contains("--self-test")) {try{SelfTest.Run();MessageBox.Show("Logic tests passed (mock EC only).","Self-test");}catch(Exception e){MessageBox.Show(e.ToString(),"Self-test failed");Environment.ExitCode=1;}return;}
            bool owner;
            // Keep the v0.0.1 mutex identity so the old version cannot control hardware at the same time.
            using (var mutex=new Mutex(true,"Local\\MSIHotkeyManager_v001",out owner)) {
                if(!owner) { if(!args.Contains("--startup"))MessageBox.Show("MSI Performance Keyboard Utility is already running."); return; }
                try {
                    bool admin=new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
                    if(!admin) { MessageBox.Show("Run the executable as administrator.","Administrator access required"); return; }
                    Application.Run(new MainWindow(args.Contains("--startup")));
                } catch(Exception ex) { MessageBox.Show(ex.ToString(),"Startup failed",MessageBoxButtons.OK,MessageBoxIcon.Error); }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
    sealed class MockEc : IEc {
        public readonly Dictionary<byte,byte> Values=new Dictionary<byte,byte>{{0xD2,0xC1},{0x34,1},{0xEB,0},{0xD4,0x0D},{0x98,0x25}};
        public string Version="17S1IMS1.1131127202316:19:46"; public int Writes; public bool IgnoreWrites; public bool UnstableFan; private int fanReads;
        public int TransientFanReads;
        public bool AutoBattery;
        public byte? RejectAddress;
        public int RejectWriteNumber;
        public readonly List<string> Trace=new List<string>();
        public string Firmware(){return Version;} public byte Read(byte address){if(address==0xD4 && TransientFanReads>0) { TransientFanReads--; return 0x9D; } if (address==0xD4 && UnstableFan) return (byte)(++fanReads%2==0?0x1D:0x0D);return Values[address];}
        public void Write(byte address,byte value){
            Writes++; Trace.Add(String.Format("{0:X2}={1:X2}",address,value));
            if(IgnoreWrites || RejectAddress==address || RejectWriteNumber==Writes)return;
            Values[address]=value;
            if(AutoBattery && address==0xD2)Values[0xEB]=(byte)(value==0xC2?0x0F:0);
        }
        public void Dispose(){}
    }
    static class SelfTest {
        static void Assert(bool b,string msg){if(!b)throw new Exception(msg);}
        static void Fails(Action work){bool failed=false;try{work();}catch(InvalidOperationException){failed=true;}Assert(failed,"Expected safe refusal");}
        public static void Run(){
            const string observed = "17S1IMS1.1131127202316:19:46";
            Assert(MainWindow.ValidMapping(0xA3,0x28,0xA3,0x26),"Default mapping");
            Assert(!MainWindow.ValidMapping(0xA3,0x28,0xA3,0x28),"Reject duplicate selector keys");
            Assert(MainWindow.ValidMapping(0xA3,0x28,0xA2,0x28),"Independent modifiers");
            Assert(MainWindow.ValidMapping(0,0,0xA3,0x26),"Disabled shortcut");
            Assert(!MainWindow.ValidMapping(0xA3,0x5B,0xA3,0x26),"Reject unsupported key");
            MainWindow.TestQueue();
            Assert(ProfileIndicator.EdgeBleed(true,96)==0,"Indicator must not cross adjacent display edge");
            Assert(ProfileIndicator.EdgeBleed(false,96)==2,"Indicator outer edge bleed");
            Assert(ProfileIndicator.EdgeBleed(true,144)==0,"Indicator adjacent edge at high DPI");
            Assert(ProfileIndicator.EdgeBleed(false,144)==3,"Indicator outer edge DPI scaling");
            Assert(Backend.NormalizeFirmware(observed)=="17S1IMS1.113","GP78 firmware plus timestamp regression");
            Assert(Backend.FirmwareAllowed("17S1IMS1.113"),"Known firmware rejected");
            Assert(Backend.FirmwareAllowed("17s1ims1.113 11272023 16:19:46"),"Separated timestamp rejected");
            foreach(string invalid in new[]{null,"","17S1IMS2.1131127202316:19:46","17S1IMS1.2131127202316:19:46","17S1IMS1.1130","17S1IMS1.113garbage","17S1IMS1.1131327202316:19:46","17S1IMS1.1131127202325:19:46","X17S1IMS1.113"})
                Assert(!Backend.FirmwareAllowed(invalid),"Invalid firmware accepted: "+invalid);
            // Exact transition order, restoration and preservation of register 98 low bits.
            foreach(Profile initial in new[]{Profile.Balanced,Profile.Silent,Profile.Extreme}) {
                var mock=new MockEc { AutoBattery=true };
                State recipe=Backend.Recipe(initial);
                mock.Values[0xD2]=recipe.Shift; mock.Values[0xEB]=recipe.Battery;
                using(var backend=new Backend(mock,_=>{})) {
                    State on=backend.ToggleBoost();
                    Assert(on.Profile==Profile.Extreme && on.BoostOn && backend.RestoreProfile==initial,"Automatic boost profile: "+initial);
                    Assert(backend.Refresh(true).BoostOn && backend.RestoreProfile==initial,"Refresh must preserve verified session");
                    State off=backend.ToggleBoost();
                    Assert(off.Profile==initial && !off.BoostOn && !backend.RestoreProfile.HasValue,"Restore profile: "+initial);
                    string expected=initial==Profile.Extreme?"98=A5,98=25":"D2=C4,98=A5,98=25,D2="+recipe.Shift.ToString("X2");
                    Assert(String.Join(",",mock.Trace)==expected,"Write order: "+String.Join(",",mock.Trace));
                }
            }
            var external=new MockEc(); external.Values[0xD2]=0xC4; external.Values[0x98]=0xA5;
            using(var backend=new Backend(external,_=>{})) {
                Assert(backend.ToggleBoost().Profile==Profile.Extreme && external.Writes==1,"External boost has no remembered profile");
            }
            var changed=new MockEc();
            using(var backend=new Backend(changed,_=>{})) {
                backend.ToggleBoost(); changed.Values[0x98]=0x25; backend.Refresh(true);
                Assert(!backend.RestoreProfile.HasValue,"External boost off cancels restoration");
                changed.Values[0x98]=0xA5;
                Assert(backend.ToggleBoost().Profile==Profile.Extreme,"Do not restore stale profile");
            }
            var stale=new MockEc();
            using(var backend=new Backend(stale,_=>{})) {
                State shown=backend.Refresh(true); stale.Values[0xD2]=0xC4;
                Fails(()=>backend.ToggleBoost(shown)); Assert(stale.Writes==0,"Stale displayed state must not write");
            }
            var transient=new MockEc { TransientFanReads=2 };
            using(var backend=new Backend(transient,_=>{})) {
                Assert(backend.Refresh(true).Stable && transient.Writes==0,"Transient fan settles read-only");
            }
            var refused=new MockEc { RejectAddress=0xD2 };
            using(var backend=new Backend(refused,_=>{})) {
                Fails(()=>backend.ToggleBoost()); Assert(refused.Writes==1 && !backend.RestoreProfile.HasValue && (refused.Values[0x98]&0x80)==0,"Failed Extreme must not enable boost");
            }
            var failedBoost=new MockEc { RejectAddress=0x98 };
            using(var backend=new Backend(failedBoost,_=>{})) {
                Fails(()=>backend.ToggleBoost()); Assert(failedBoost.Writes==2 && !backend.RestoreProfile.HasValue && failedBoost.Values[0xD2]==0xC4,"Failed enable must stop without rollback");
            }
            var failedOff=new MockEc();
            using(var backend=new Backend(failedOff,_=>{})) {
                backend.ToggleBoost(); failedOff.RejectAddress=0x98;
                Fails(()=>backend.ToggleBoost()); Assert(failedOff.Writes==3 && failedOff.Values[0xD2]==0xC4 && !backend.RestoreProfile.HasValue,"Failed off must not restore profile");
            }
            var failedRestore=new MockEc();
            using(var backend=new Backend(failedRestore,_=>{})) {
                backend.ToggleBoost(); failedRestore.RejectAddress=0xD2;
                Fails(()=>backend.ToggleBoost()); Assert(failedRestore.Writes==4 && (failedRestore.Values[0x98]&0x80)==0 && !backend.RestoreProfile.HasValue,"Failed restore must not re-enable boost");
            }
            var e=new MockEc();using(var b=new Backend(e,_=>{})){
                Assert(b.Firmware=="17S1IMS1.113","Firmware display");
                Assert(b.Check(true).Profile==Profile.Balanced,"Balanced decode");Assert(e.Writes==0,"Read-only touched EC");
                e.UnstableFan=true; b.Check(true); Fails(()=>b.ToggleBoost()); Assert(e.Writes==0,"Changing fan must block write"); e.UnstableFan=false;
                b.SetProfile(Profile.Extreme);
                Assert(b.ToggleBoost().BoostOn && e.Values[0x98]==0xA5,"Boost must preserve low bits");
                int writes=e.Writes;Fails(()=>b.SetProfile(Profile.Balanced));Assert(writes==e.Writes,"Profile must not switch with boost enabled");
                Assert(!b.ToggleBoost().BoostOn && e.Values[0x98]==0x25,"Boost off");
                foreach(var p in new[]{Profile.Silent,Profile.Balanced,Profile.Extreme})Assert(b.SetProfile(p).Profile==p,"Profile decode/readback failed: "+p);
                e.Values[0xD4]=0x8D;writes=e.Writes;Fails(()=>b.ToggleBoost());Assert(writes==e.Writes,"Unknown fan mode must block writes");e.Values[0xD4]=0x0D;
                e.Version="17S1IMS1.115";Fails(()=>b.ToggleBoost());Assert(writes==e.Writes,"Changed firmware must block writes");
                e.Version="17S1IMS1.1131127202316:19:47";Fails(()=>b.ToggleBoost());Assert(writes==e.Writes,"Changed build identity must block writes");e.Version=observed;
                e.IgnoreWrites=true;Fails(()=>b.ToggleBoost());Assert(e.Writes==writes+1,"Failed readback should stop after one write");
            }
        }
    }
}

