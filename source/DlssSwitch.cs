// FC 27 DLSS Switch v1.4.3
// Switches DLSS Super Resolution / DLAA and the engine's own AMD FSR 3 upscaler in EA SPORTS FC 27 at runtime
// via global hotkeys and a tray menu. FSR 3 runs on every GPU; DLSS is offered only when an NVIDIA GPU is present.
// It writes the upscaler mode into the game's WorldRenderSettings objects. Field offsets, enum values and the
// objects' vtables are looked up by name in the engine's reflection data, so the tool adapts to game updates.
// v1.2: every object is identified by its type and checked field by field (flags, enums, floats), looked at twice
// before the first write and checked again before every write; addresses from earlier sessions are never reused.
// v1.3: only the settings of the main game view are changed (other views such as reflections and previews are left
// alone), and settings that appear later get a longer second look - against crashes while a match loads.
// v1.4.3: every object is also identified by the engine's own type data (type pointer and reference count in the
// object header), so objects the game has already released are no longer written to. The log shows when the game
// resets the upscaler at a scene change. The wait times can be changed in the settings file (defaults as in v1.3).
// v1.4.3: verify settings after changes. Resolution is estimated from client dimensions.

// Requires the NVIDIA Streamline/DLSS DLLs in the game folder (checked at startup).
// Compiles with the C# 5 compiler that ships with Windows (.NET Framework 4.x), see build.ps1.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("FC 27 DLSS Switch")]
[assembly: AssemblyProduct("FC 27 DLSS Mod")]
[assembly: AssemblyDescription("DLSS / DLAA / FSR 3 switch for EA SPORTS FC 27")]
[assembly: AssemblyVersion("1.4.3.0")]
[assembly: AssemblyFileVersion("1.4.3.0")]

public static class Program
{
    [STAThread]
    public static void Main()
    {
        bool created;
        using (Mutex mx = new Mutex(true, "FC27_DLSS_Switch_v1", out created))
        {
            if (!created)
            {
                MessageBox.Show("The FC 27 DLSS Switch is already running.\nYou can find its icon in the bottom right of the taskbar.", "FC 27 DLSS Switch", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Start(AppDomain.CurrentDomain.BaseDirectory);
        }
    }

    public static void Start(string dir)
    {
        string crashLog = Path.Combine(dir, "FC27_DLSS_Switch_errors.txt");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
        {
            try { File.AppendAllText(crashLog, DateTime.Now.ToString("s") + "  " + e.Exception + Environment.NewLine); } catch { }
        };
        AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
        {
            try { File.AppendAllText(crashLog, DateTime.Now.ToString("s") + "  " + e.ExceptionObject + Environment.NewLine); } catch { }
        };
        Application.EnableVisualStyles();
        try { Application.SetCompatibleTextRenderingDefault(false); } catch { }
        try { Application.Run(new DlssSwitch(dir)); }
        catch (Exception e) {
            MessageBox.Show(e.Message,"FC 27 DLSS Switch 1.4.3",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Access to the game process
// ---------------------------------------------------------------------------------------------
public class Proc
{
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr addr, out MBI info, IntPtr len);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out uint code);

    [StructLayout(LayoutKind.Sequential)]
    public struct MBI { public ulong BaseAddress; public ulong AllocationBase; public uint AllocationProtect; public uint pad1; public ulong RegionSize; public uint State; public uint Protect; public uint Type; public uint pad2; }

    public IntPtr H = IntPtr.Zero;
    public int Pid;
    public ulong Base, ImgSize;
    public int LastError;

    public static Proc Open(int pid)
    {
        Proc p = new Proc();
        p.Pid = pid;
        p.H = OpenProcess(0x0010 | 0x0020 | 0x0008 | 0x0400, false, pid);
        if (p.H == IntPtr.Zero) p.LastError = Marshal.GetLastWin32Error();
        return p;
    }
    public void Close() { if (H != IntPtr.Zero) { CloseHandle(H); H = IntPtr.Zero; } }
    public virtual bool Alive() { uint c; return H != IntPtr.Zero && GetExitCodeProcess(H, out c) && c == 259; }
    public virtual byte[] Read(ulong a, int n)
    {
        if (n <= 0 || H == IntPtr.Zero) return null;
        byte[] b = new byte[n];
        IntPtr got;
        if (!ReadProcessMemory(H, (IntPtr)(long)a, b, (IntPtr)n, out got) || (long)got != n) return null;
        return b;
    }
    public virtual int ReadInto(ulong a, byte[] buf, int n)
    {
        IntPtr got;
        if (H == IntPtr.Zero || !ReadProcessMemory(H, (IntPtr)(long)a, buf, (IntPtr)n, out got)) return 0;
        return (int)(long)got;
    }
    public virtual bool Write32(ulong a, uint v)
    {
        byte[] b = BitConverter.GetBytes(v);
        IntPtr w;
        return H != IntPtr.Zero && WriteProcessMemory(H, (IntPtr)(long)a, b, (IntPtr)4, out w) && (long)w == 4;
    }
    public virtual bool Query(ulong a, out MBI m)
    {
        return VirtualQueryEx(H, (IntPtr)(long)a, out m, (IntPtr)Marshal.SizeOf(typeof(MBI))) != IntPtr.Zero;
    }
    public bool InImage(ulong a) { return a >= Base && a < Base + ImgSize; }
}

// ---------------------------------------------------------------------------------------------
// Where the settings live inside a WorldRenderSettings object and which values are valid
// ---------------------------------------------------------------------------------------------
public class WrsLayout
{
    public int OffCs, OffUp, OffFg, OffN, OffFs, Size;
    public uint[] Up = new uint[6];             // DLSS:  index 1..5 = Ultra Performance .. DLAA
    public uint[] UpFsr = new uint[6];          // FSR 3: index 1..5 = Ultra Performance .. Native AA
    public bool HasFsr;
    public uint FsNone, FsTu, FgOff;
    public Dictionary<uint, bool> UpSet = new Dictionary<uint, bool>();
    public Dictionary<uint, bool> FsSet = new Dictionary<uint, bool>();
    public Dictionary<uint, bool> FgSet = new Dictionary<uint, bool>();
    public List<int> Bools = new List<int>();
    public List<int> EnumOffs = new List<int>();
    public List<Dictionary<uint, bool>> EnumSets = new List<Dictionary<uint, bool>>();
    public List<int> Floats = new List<int>();
    public int MinTrue;
    public ulong NameStr;
    public string Source = "";
    public bool Strong;          // true = every flag / enum / float field of the class is checked (engine data available)
    public WrsLayout Full;       // the complete engine layout when this one is limited to a smaller window (diagnostics)
    public Dictionary<string, int> BoolByName = new Dictionary<string, int>();   // Boolean field name -> offset (engine data only)

    static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }

    public const int WHY_OK = 0, WHY_TYPE = 1, WHY_MAIN = 2, WHY_ENUM = 3, WHY_FLAG = 4, WHY_FLOAT = 5;
    public static readonly string[] WhyText = { "ok", "type", "upscaler fields", "enum fields", "flag fields", "float fields" };

    // Structural check of a candidate object that starts at b[o]. Returns WHY_OK or the first failed group.
    public int Why(byte[] b, int o, Proc p)
    {
        if (b == null || o < 0 || o + Size > b.Length) return WHY_TYPE;
        if (!p.InImage(BitConverter.ToUInt64(b, o))) return WHY_TYPE;
        if (!UpSet.ContainsKey(U32(b, o + OffUp))) return WHY_MAIN;
        if (!FsSet.ContainsKey(U32(b, o + OffFs))) return WHY_MAIN;
        if (!FgSet.ContainsKey(U32(b, o + OffFg))) return WHY_MAIN;
        if (U32(b, o + OffN) > 8) return WHY_MAIN;
        float cs = BitConverter.ToSingle(b, o + OffCs);
        if (!(cs >= 0.05f && cs <= 8f)) return WHY_MAIN;
        for (int i = 0; i < EnumOffs.Count; i++)
            if (!EnumSets[i].ContainsKey(U32(b, o + EnumOffs[i]))) return WHY_ENUM;
        int trues = 0;
        for (int i = 0; i < Bools.Count; i++)
        {
            byte v = b[o + Bools[i]];
            if (v > 1) return WHY_FLAG;
            trues += v;
        }
        if (trues < MinTrue) return WHY_FLAG;
        // Settings floats are ordinary numbers. NaN or a tiny non-zero value means the bytes belong to something
        // else (typically half of a pointer).
        for (int i = 0; i < Floats.Count; i++)
        {
            float f = BitConverter.ToSingle(b, o + Floats[i]);
            if (float.IsNaN(f)) return WHY_FLOAT;
            float a = Math.Abs(f);
            if (a != 0f && a < 1e-20f) return WHY_FLOAT;
        }
        return WHY_OK;
    }
    public bool Check(byte[] b, int o, Proc p) { return Why(b, o, p) == WHY_OK; }

    // The same layout, checked only within the first 'size' bytes of the object.
    public WrsLayout Window(int size)
    {
        WrsLayout c = (WrsLayout)MemberwiseClone();
        c.Size = size;
        c.Bools = new List<int>();
        foreach (int x in Bools) if (x + 1 <= size) c.Bools.Add(x);
        c.Floats = new List<int>();
        foreach (int x in Floats) if (x + 4 <= size) c.Floats.Add(x);
        c.EnumOffs = new List<int>();
        c.EnumSets = new List<Dictionary<uint, bool>>();
        for (int i = 0; i < EnumOffs.Count; i++)
            if (EnumOffs[i] + 4 <= size) { c.EnumOffs.Add(EnumOffs[i]); c.EnumSets.Add(EnumSets[i]); }
        c.MinTrue = 0;
        c.Strong = Strong && c.Bools.Count + c.EnumOffs.Count >= 8;
        c.Full = this;
        return c;
    }
    // Same offsets and values, without the per-field checks (used when the field data does not fit the objects).
    public WrsLayout Basic()
    {
        WrsLayout c = (WrsLayout)MemberwiseClone();
        c.Bools = new List<int>(); c.Floats = new List<int>(); c.EnumOffs = new List<int>(); c.EnumSets = new List<Dictionary<uint, bool>>();
        c.MinTrue = 0; c.Strong = false; c.Full = null;
        c.Source = Source + ", basic checks";
        return c;
    }
    public string Counts() { return Bools.Count + " flags, " + EnumOffs.Count + " enum fields, " + Floats.Count + " floats in 0x" + Size.ToString("X") + " bytes"; }

    // Values of the FC27.exe build with PE timestamp 0x6AD922D1 (used only if the engine lookup fails).
    public static WrsLayout Builtin(ulong imgBase)
    {
        WrsLayout L = new WrsLayout();
        L.OffCs = 0xB0; L.OffUp = 0xCC; L.OffFg = 0x170; L.OffN = 0x1AC; L.OffFs = 0x1C0; L.Size = 0x2E8;
        L.Up[1] = 0x400; L.Up[2] = 0x401; L.Up[3] = 0x402; L.Up[4] = 0x403; L.Up[5] = 0x406;
        L.UpFsr[1] = 0x800; L.UpFsr[2] = 0x801; L.UpFsr[3] = 0x802; L.UpFsr[4] = 0x803; L.UpFsr[5] = 0x806;
        L.HasFsr = true;
        uint[] all = { 0x0, 0x1, 0x2, 0x3, 0x4, 0x200, 0x201, 0x202, 0x203, 0x204, 0x300, 0x301, 0x302, 0x303, 0x306, 0x307,
                       0x400, 0x401, 0x402, 0x403, 0x406, 0x500, 0x501, 0x502, 0x503, 0x504, 0x505, 0x506, 0x600, 0x601, 0x602, 0x603, 0x604,
                       0x700, 0x701, 0x702, 0x703, 0x706, 0x800, 0x801, 0x802, 0x803, 0x804, 0x806, 0x900, 0x901, 0x902, 0x903, 0x906,
                       0xA00, 0xA01, 0xA02, 0xA03, 0xA04 };
        foreach (uint v in all) L.UpSet[v] = true;
        for (uint v = 0; v <= 2; v++) { L.FsSet[v] = true; L.FgSet[v] = true; }
        L.FsNone = 0; L.FsTu = 2; L.FgOff = 0;
        L.MinTrue = 0;
        L.NameStr = imgBase + 0xAEA2870UL;
        L.Source = "built-in values";
        return L;
    }
}

// ---------------------------------------------------------------------------------------------
// Reads the Frostbite type information (class / field / enum descriptions) from the game image.
// Layout of a member info block: +0x00 name, +0x32 u16 count, +0x38 super TypeInfo, +0x40 entry array;
// field entries (0x20 bytes): +0x00 name, +0x10 u32 offset, +0x18 type; enum entries: +0x18 u32 value.
// ---------------------------------------------------------------------------------------------
public class Resolver
{
    class Sec { public string Name; public ulong Va; public uint Size; public uint Flags; public byte[] Data; public bool Code { get { return (Flags & 0x20) != 0; } } }
    class Field { public string Name; public uint Offset; public ulong Type; public string TypeName; }

    Proc P;
    Action<string> Log;
    List<Sec> Secs = new List<Sec>();

    public Resolver(Proc p, Action<string> log) { P = p; Log = log; }

    static ulong U64(byte[] b, int o) { return BitConverter.ToUInt64(b, o); }
    static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }

    byte[] ReadBig(ulong addr, uint size)
    {
        byte[] all = new byte[size];
        const int CH = 1 << 20;
        byte[] part = new byte[CH];
        for (uint off = 0; off < size; off += CH)
        {
            int n = (int)Math.Min(CH, size - off);
            int g = P.ReadInto(addr + off, part, n);
            if (g > 0) Buffer.BlockCopy(part, 0, all, (int)off, Math.Min(g, n));
        }
        return all;
    }
    Sec SecOf(ulong a) { foreach (Sec s in Secs) if (a >= s.Va && a < s.Va + s.Size) return s; return null; }
    byte[] ReadAt(ulong addr, int n)
    {
        Sec s = SecOf(addr);
        if (s != null && s.Data != null && addr + (ulong)n <= s.Va + s.Size)
        {
            byte[] r = new byte[n];
            Buffer.BlockCopy(s.Data, (int)(addr - s.Va), r, 0, n);
            return r;
        }
        return P.Read(addr, n);
    }
    ulong Q(ulong addr) { byte[] b = ReadAt(addr, 8); return b == null ? 0 : U64(b, 0); }
    string CStr(ulong addr)
    {
        if (!P.InImage(addr)) return null;
        Sec s = SecOf(addr);
        if (s == null || s.Data == null) return null;
        int o = (int)(addr - s.Va);
        StringBuilder sb = new StringBuilder();
        for (int i = o; i < s.Data.Length && i < o + 160; i++)
        {
            byte c = s.Data[i];
            if (c == 0) return sb.Length > 0 ? sb.ToString() : null;
            if (c < 0x20 || c > 0x7E) return null;
            sb.Append((char)c);
        }
        return null;
    }
    List<ulong> FindString(string str)
    {
        List<ulong> res = new List<ulong>();
        byte[] pat = Encoding.ASCII.GetBytes("\0" + str + "\0");
        foreach (Sec s in Secs)
        {
            if (s.Code || s.Data == null) continue;
            byte[] d = s.Data;
            for (int i = 0; i + pat.Length <= d.Length; i++)
            {
                if (d[i + 1] != pat[1]) continue;
                bool ok = true;
                for (int j = 0; j < pat.Length; j++) if (d[i + j] != pat[j]) { ok = false; break; }
                if (ok) res.Add(s.Va + (ulong)i + 1);
            }
        }
        return res;
    }
    List<ulong> FindPointersTo(ulong target)
    {
        List<ulong> res = new List<ulong>();
        foreach (Sec s in Secs)
        {
            if (s.Code || s.Data == null) continue;
            byte[] d = s.Data;
            for (int i = 0; i + 8 <= d.Length; i += 8) if (U64(d, i) == target) res.Add(s.Va + (ulong)i);
        }
        return res;
    }
    bool LooksLikeInfo(ulong d, out ushort count, out ulong arr)
    {
        count = 0; arr = 0;
        byte[] h = ReadAt(d, 0x48);
        if (h == null) return false;
        count = BitConverter.ToUInt16(h, 0x32);
        arr = U64(h, 0x40);
        if (count == 0 || count > 4000 || !P.InImage(arr)) return false;
        return CStr(Q(arr)) != null;
    }
    string TypeName(ulong typeInfo)
    {
        if (!P.InImage(typeInfo)) return "?";
        string n = CStr(Q(Q(typeInfo)));
        return n ?? "?";
    }

    // Enum: first info block named 'name' whose entries carry the prefix 'name_'.
    Dictionary<string, uint> LoadEnum(string name)
    {
        foreach (ulong sa in FindString(name))
            foreach (ulong loc in FindPointersTo(sa))
            {
                ushort cnt; ulong arr;
                if (!LooksLikeInfo(loc, out cnt, out arr)) continue;
                Dictionary<string, uint> r = new Dictionary<string, uint>();
                bool prefixed = false;
                for (int i = 0; i < cnt; i++)
                {
                    byte[] e = ReadAt(arr + (ulong)(i * 0x20), 0x20);
                    if (e == null) break;
                    string n = CStr(U64(e, 0));
                    if (n == null) continue;
                    r[n] = U32(e, 0x18);
                    if (n.StartsWith(name + "_", StringComparison.Ordinal)) prefixed = true;
                }
                if (prefixed) return r;
            }
        return new Dictionary<string, uint>();
    }

    // All fields of a class including its base classes, starting at a class info block.
    List<Field> CollectFields(ulong d)
    {
        List<Field> res = new List<Field>();
        int depth = 0;
        while (d != 0 && depth < 12)
        {
            ushort cnt; ulong arr;
            if (LooksLikeInfo(d, out cnt, out arr))
            {
                for (int i = 0; i < cnt; i++)
                {
                    byte[] e = ReadAt(arr + (ulong)(i * 0x20), 0x20);
                    if (e == null) break;
                    Field f = new Field();
                    f.Name = CStr(U64(e, 0)) ?? "?";
                    f.Offset = U32(e, 0x10);
                    f.Type = U64(e, 0x18);
                    f.TypeName = TypeName(f.Type);
                    res.Add(f);
                }
            }
            ulong sup = Q(d + 0x38);
            if (!P.InImage(sup)) break;
            ulong sd = Q(sup);
            if (sd == d || !P.InImage(sd)) break;
            d = sd;
            depth++;
        }
        return res;
    }
    bool FieldEntryOk(ulong e)
    {
        byte[] b = ReadAt(e, 0x20);
        if (b == null) return false;
        if (CStr(U64(b, 0)) == null) return false;
        ulong t = U64(b, 0x18);
        if (!P.InImage(t) || TypeName(t) == "?") return false;
        return U32(b, 0x10) < 0x10000;
    }
    // Fallback: the field array that contains the entry 'fieldName' of type 'typeName'.
    List<Field> FieldsAround(string fieldName, string typeName)
    {
        List<Field> res = new List<Field>();
        foreach (ulong sa in FindString(fieldName))
            foreach (ulong e in FindPointersTo(sa))
            {
                if (!FieldEntryOk(e) || TypeName(Q(e + 0x18)) != typeName) continue;
                ulong st = e;
                while (FieldEntryOk(st - 0x20)) st -= 0x20;
                for (ulong x = st; FieldEntryOk(x); x += 0x20)
                {
                    byte[] b = ReadAt(x, 0x20);
                    Field f = new Field();
                    f.Name = CStr(U64(b, 0)); f.Offset = U32(b, 0x10); f.Type = U64(b, 0x18); f.TypeName = TypeName(f.Type);
                    res.Add(f);
                }
                return res;
            }
        return res;
    }
    static Field Get(List<Field> fs, string n) { foreach (Field f in fs) if (f.Name == n) return f; return null; }
    static bool HasKeyFields(List<Field> fs)
    {
        return Get(fs, "TemporalUpsampleMode") != null && Get(fs, "FrameSynthesisMode") != null && Get(fs, "NvidiaFrameGenerationMode") != null
            && Get(fs, "NvidiaFrameGenerationNumGeneratedFrames") != null && Get(fs, "TemporalUpsampleCustomScale") != null;
    }

    public WrsLayout Resolve()
    {
        Stopwatch sw = Stopwatch.StartNew();
        byte[] hdr = P.Read(P.Base, 0x1000);
        if (hdr == null) return null;
        int pe = BitConverter.ToInt32(hdr, 0x3C);
        if (pe <= 0 || pe > 0xE00) return null;
        int nsec = BitConverter.ToUInt16(hdr, pe + 6);
        int opt = BitConverter.ToUInt16(hdr, pe + 20);
        for (int i = 0; i < nsec; i++)
        {
            int o = pe + 24 + opt + i * 40;
            if (o + 40 > hdr.Length) break;
            Sec s = new Sec();
            s.Name = Encoding.ASCII.GetString(hdr, o, 8).TrimEnd('\0');
            s.Size = BitConverter.ToUInt32(hdr, o + 8);
            s.Va = P.Base + BitConverter.ToUInt32(hdr, o + 12);
            s.Flags = BitConverter.ToUInt32(hdr, o + 36);
            if (!s.Code && s.Size > 0 && s.Size < 0x10000000) s.Data = ReadBig(s.Va, s.Size);
            Secs.Add(s);
        }
        try
        {
            Dictionary<string, Dictionary<string, uint>> enums = new Dictionary<string, Dictionary<string, uint>>();
            string[] enumNames = { "TemporalUpsampleMode", "FrameSynthesisMode", "NvidiaFrameGenerationMode", "NvidiaReflexMode", "PostProcessAAMode",
                                   "AmdFrameGenerationMode", "IntelXeFGMode", "TemporalUpsampleAutoReactiveMethod" };
            foreach (string en in enumNames) enums[en] = LoadEnum(en);

            Dictionary<string, uint> eUp = enums["TemporalUpsampleMode"], eFs = enums["FrameSynthesisMode"], eFg = enums["NvidiaFrameGenerationMode"];
            string[] upNames = { "", "TemporalUpsampleMode_DLSS_Ultra_Performance", "TemporalUpsampleMode_DLSS_Performance", "TemporalUpsampleMode_DLSS_Balanced",
                                 "TemporalUpsampleMode_DLSS_Quality", "TemporalUpsampleMode_DLSS_DLAA" };
            WrsLayout L = new WrsLayout();
            for (int i = 1; i <= 5; i++)
            {
                uint v;
                if (!eUp.TryGetValue(upNames[i], out v)) { Log("Engine: enum value " + upNames[i] + " missing"); return null; }
                L.Up[i] = v;
            }
            string[] fsrNames = { "", "TemporalUpsampleMode_Fsr3Upsampler_Ultra_Performance", "TemporalUpsampleMode_Fsr3Upsampler_Performance",
                                  "TemporalUpsampleMode_Fsr3Upsampler_Balanced", "TemporalUpsampleMode_Fsr3Upsampler_Quality", "TemporalUpsampleMode_Fsr3Upsampler_Native" };
            L.HasFsr = true;
            for (int i = 1; i <= 5; i++)
            {
                uint v;
                if (eUp.TryGetValue(fsrNames[i], out v)) L.UpFsr[i] = v;
                else L.HasFsr = false;
            }
            if (!L.HasFsr) Log("Engine: FSR 3 values missing - FSR 3 is not available in this game version");
            if (!eFs.TryGetValue("FrameSynthesisMode_None", out L.FsNone) || !eFs.TryGetValue("FrameSynthesisMode_TemporalUpsample", out L.FsTu)
                || !eFg.TryGetValue("NvidiaFrameGenerationMode_Disabled", out L.FgOff))
            { Log("Engine: FrameSynthesis / FrameGeneration values missing"); return null; }
            foreach (uint v in eUp.Values) L.UpSet[v] = true;
            foreach (uint v in eFs.Values) L.FsSet[v] = true;
            foreach (uint v in eFg.Values) L.FgSet[v] = true;

            List<Field> fields = null;
            List<ulong> nameStrs = FindString("WorldRenderSettings");
            foreach (ulong sa in nameStrs)
            {
                foreach (ulong loc in FindPointersTo(sa))
                {
                    List<Field> fs = CollectFields(loc);
                    if (HasKeyFields(fs)) { fields = fs; break; }
                }
                if (fields != null) break;
            }
            if (fields == null)
            {
                List<Field> fs = FieldsAround("TemporalUpsampleMode", "TemporalUpsampleMode");
                if (HasKeyFields(fs)) fields = fs;
            }
            if (fields == null) { Log("Engine: WorldRenderSettings fields not found"); return null; }
            if (nameStrs.Count > 0) L.NameStr = nameStrs[0];

            Field fUp = Get(fields, "TemporalUpsampleMode"), fFs = Get(fields, "FrameSynthesisMode"), fFg = Get(fields, "NvidiaFrameGenerationMode");
            Field fN = Get(fields, "NvidiaFrameGenerationNumGeneratedFrames"), fCs = Get(fields, "TemporalUpsampleCustomScale");
            L.OffUp = (int)fUp.Offset; L.OffFs = (int)fFs.Offset; L.OffFg = (int)fFg.Offset; L.OffN = (int)fN.Offset; L.OffCs = (int)fCs.Offset;

            Field fb = Get(fields, "TemporalUpsampleAutoReactiveEnable");
            string boolName = fb != null ? fb.TypeName : "Boolean";
            uint maxEnd = 0;
            foreach (Field f in fields) if (f.Offset < 0x4000 && f.Offset + 8 > maxEnd) maxEnd = f.Offset + 8;
            L.Size = (int)((maxEnd + 7) & ~7u);
            Dictionary<uint, bool> seen = new Dictionary<uint, bool>();
            foreach (Field f in fields)
            {
                if (f.Offset + 4 > (uint)L.Size || seen.ContainsKey(f.Offset)) continue;
                seen[f.Offset] = true;
                if (f.TypeName == boolName) { L.Bools.Add((int)f.Offset); if (!L.BoolByName.ContainsKey(f.Name)) L.BoolByName[f.Name] = (int)f.Offset; }
                else if (f.TypeName == "Float32") L.Floats.Add((int)f.Offset);
                else if (enums.ContainsKey(f.TypeName) && enums[f.TypeName].Count > 0)
                {
                    Dictionary<uint, bool> set = new Dictionary<uint, bool>();
                    foreach (uint v in enums[f.TypeName].Values) set[v] = true;
                    L.EnumOffs.Add((int)f.Offset);
                    L.EnumSets.Add(set);
                }
            }
            L.MinTrue = L.Bools.Count >= 40 ? 8 : 0;
            L.Strong = L.Bools.Count + L.EnumOffs.Count >= 8;
            L.Source = "Engine (" + fields.Count + " fields, " + L.Bools.Count + " flags, " + L.EnumOffs.Count + " enum fields, " + L.Floats.Count + " floats, " + sw.ElapsedMilliseconds + " ms)";
            int[] offs = { L.OffUp, L.OffFs, L.OffFg, L.OffN, L.OffCs };
            foreach (int o in offs) if (o <= 8 || o + 4 > L.Size) { Log("Engine: implausible offset 0x" + o.ToString("X")); return null; }
            return L;
        }
        finally
        {
            foreach (Sec s in Secs) s.Data = null;
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Settings file (keys, OSD)
// ---------------------------------------------------------------------------------------------
public class Config
{
    public uint Mods = 0x2;
    public string ModText = "Ctrl";
    public uint[] Vk = { 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x7B, 0x73 };    // F5 .. F12, F4 (menu)
    public string Gpu = "auto";
    public bool Osd = true;
    public bool ControllerTitleClick = true;
    public bool Controller = true, PadBumpers = false, PadFocus = true;
    public int PadSlot = 0;
    public int OsdX = 24, OsdY = 24;
    public bool NoDefaults = false;
    public bool MainViewOnly = true;     // change only the settings of the main game view (not reflections, previews, ...)
    public bool LogObjects = true;       // write one line per settings object to the log (for troubleshooting)
    public bool ExactTypes = true;       // identify objects by the engine's type data; skip objects the game released

    public int WaitNewMs = 500;          // a new object must stay unchanged this long before the first write
    public int WaitLateMs = 2000;        // ... and this long when it appears after the first 30 seconds (new scene)
    public int WaitAfterResetMs = 0;     // wait before setting the upscaler again after the game reset it (0 = at once)
    static readonly string[] KeyIds = { "key_toggle", "key_ultraperformance", "key_performance", "key_balanced", "key_quality", "key_native", "key_status", "key_upscaler", "key_menu" };
    static readonly string[] KeyIdsDe = { "taste_anaus", "taste_ultraperformance", "taste_performance", "taste_balanced", "taste_quality", "taste_dlaa", "taste_status", "taste_upscaler", "taste_menue" };

    public string KeyText(int i)
    {
        if (Vk[i] == 0) return "-";
        string k = ((Keys)Vk[i]).ToString();
        if (k.Length == 2 && k[0] == 'D' && char.IsDigit(k[1])) k = k.Substring(1);
        return (ModText.Length > 0 ? ModText + "+" : "") + k;
    }

    public static Config Load(string path, Action<string> log)
    {
        Config c = new Config();
        try
        {
            if (!File.Exists(path)) { File.WriteAllText(path, DefaultText.Replace("\n", "\r\n"), Encoding.UTF8); return c; }
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                int sc = val.IndexOf(';');
                if (sc >= 0) val = val.Substring(0, sc).Trim();
                int iv;
                if (key == "modifier" || key == "modifikator") ParseMods(c, val, log);
                else if (key == "controller") c.Controller = val != "0";
                else if (key == "controllertitleclick") c.ControllerTitleClick = val != "0";
                else if (key == "controllerfocus") c.PadFocus = val != "0";
                else if (key == "controllerchord") c.PadBumpers = val.Equals("Bumpers",StringComparison.OrdinalIgnoreCase);
                else if (key == "controllerslot" && int.TryParse(val,out iv) && iv>=0 && iv<=4) c.PadSlot = iv;
                else if (key == "osd") c.Osd = val != "0";
                else if (key == "osd_x") { if (int.TryParse(val, out iv)) c.OsdX = iv; }
                else if (key == "osd_y") { if (int.TryParse(val, out iv)) c.OsdY = iv; }
                else if (key == "nodefaults" || key == "ohnevorgaben") c.NoDefaults = val == "1";
                else if (key == "mainviewonly") c.MainViewOnly = val != "0";
                else if (key == "logobjects") c.LogObjects = val != "0";
                else if (key == "exacttypes") c.ExactTypes = val != "0";

                else if (key == "waitnewms") { if (int.TryParse(val, out iv)) c.WaitNewMs = Clamp(iv, 100, 10000, key, log); }
                else if (key == "waitlatems") { if (int.TryParse(val, out iv)) c.WaitLateMs = Clamp(iv, 100, 20000, key, log); }
                else if (key == "waitafterresetms") { if (int.TryParse(val, out iv)) c.WaitAfterResetMs = Clamp(iv, 0, 10000, key, log); }
                else if (key == "gpu" || key == "grafikkarte")
                {
                    string g = val.ToLowerInvariant();
                    if (g == "andere") g = "other";
                    if (g == "nvidia" || g == "amd" || g == "intel" || g == "other" || g == "auto") c.Gpu = g;
                    else log("Unknown GPU setting '" + val + "' - using Auto");
                }
                else
                {
                    int idx = Array.IndexOf(KeyIds, key);
                    if (idx < 0) idx = Array.IndexOf(KeyIdsDe, key);
                    if (idx >= 0) c.Vk[idx] = ParseKey(val, c.Vk[idx], log);
                }
            }
        }
        catch (Exception ex) { log("Settings file: " + ex.Message); }
        return c;
    }
    static int Clamp(int v, int lo, int hi, string key, Action<string> log)
    {
        if (v >= lo && v <= hi) return v;
        int r = v < lo ? lo : hi;
        log("Setting '" + key + "' = " + v + " is outside " + lo + " .. " + hi + " - using " + r);
        return r;
    }
    static uint ParseKey(string s, uint def, Action<string> log)
    {
        string t = s.Trim();
        if (t.Length == 0 || t.Equals("None", StringComparison.OrdinalIgnoreCase) || t.Equals("Keine", StringComparison.OrdinalIgnoreCase)) return 0;
        if (t.Length == 1 && char.IsDigit(t[0])) t = "D" + t;
        try
        {
            Keys k = (Keys)Enum.Parse(typeof(Keys), t, true);
            uint v = (uint)(k & Keys.KeyCode);
            if (v != 0) return v;
        }
        catch { }
        log("Unknown key '" + s + "' - using default");
        return def;
    }
    static void ParseMods(Config c, string s, Action<string> log)
    {
        uint m = 0;
        List<string> txt = new List<string>();
        foreach (string part in s.Split('+'))
        {
            string p = part.Trim().ToLowerInvariant();
            if (p == "ctrl" || p == "control" || p == "strg") { m |= 2; txt.Add("Ctrl"); }
            else if (p == "alt") { m |= 1; txt.Add("Alt"); }
            else if (p == "shift" || p == "umschalt") { m |= 4; txt.Add("Shift"); }
            else if (p == "win") { m |= 8; txt.Add("Win"); }
            else if (p == "none" || p == "keine" || p.Length == 0) { }
            else log("Unknown modifier '" + part + "'");
        }
        c.Mods = m;
        c.ModText = string.Join("+", txt.ToArray());
    }

    const string DefaultText =
        "; FC 27 DLSS Switch v1.4.3 - settings\n" +
        "; Changes take effect after restarting the switch (tray icon > Exit, then start it again).\n" +
        ";\n" +
        "; Modifier: Ctrl, Alt, Shift, Win or None (can be combined with +, e.g. Ctrl+Alt)\n" +
        "; Keys: F1-F12, A-Z, 0-9, NumPad0-NumPad9, Insert, Home, PageUp ... or None (key disabled)\n" +
        "Modifier=Ctrl\n" +
        "Key_Toggle=F5\n" +
        "Key_UltraPerformance=F6\n" +
        "Key_Performance=F7\n" +
        "Key_Balanced=F8\n" +
        "Key_Quality=F9\n" +
        "Key_Native=F10\n" +
        "Key_Status=F11\n" +
        "; Switch between DLSS and FSR 3 (NVIDIA graphics cards only)\n" +
        "Key_Upscaler=F12\n" +
        "; Open and close the menu (upscaler, render resolution)\n" +
        "Key_Menu=F4\n" +
        "; XInput. Hold LT + RT + View for 0.8 seconds. Bumpers uses LT + RT + LB + RB instead.\n" +
        "Controller=1\nControllerChord=View\n" +
        "; Slot 0 accepts any controller, 1-4 select one. Focus 0 keeps the game in front.\n" +
        "ControllerSlot=0\nControllerFocus=1\nControllerTitleClick=1\n" +

        "\n" +
        "; Graphics card: Auto (detected automatically), NVIDIA, AMD or Intel.\n" +
        "; NVIDIA gets DLSS and FSR 3, AMD and Intel get FSR 3 only.\n" +
        "GPU=Auto\n" +
        "\n" +
        "; On-screen display when switching: 1 = on, 0 = off\n" +
        "OSD=1\n" +
        "; Position of the display in pixels (top left = 24, 24)\n" +
        "OSD_X=24\n" +
        "OSD_Y=24\n" +
        "\n" +
        "; 1 = DLSS / FSR 3 only for the main game view (recommended)\n" +
        "; 0 = for every view, like version 1.2\n" +
        "MainViewOnly=1\n" +
        "\n" +
        "; 1 = write one line per graphics settings object to the log (helps with troubleshooting)\n" +
        "LogObjects=1\n" +
        "\n" +
        "; Testing only: 1 = ignore saved and built-in memory addresses and search everything again\n" +
        "NoDefaults=0\n" +
        "\n" +
        "; ---- Advanced. The values below behave like version 1.3, except ExactTypes. ----\n" +
        "; 1 = identify the settings by the engine's own type data and leave alone what is not in use (working copies,\n" +
        ";     objects the game has released)\n" +
        "; 0 = identify them like version 1.3\n" +
        "ExactTypes=1\n" +
        "; Wait before the first write to new settings, in milliseconds: WaitNewMs in the first 30 seconds of a game\n" +
        "; session, WaitLateMs for settings that appear later (new scene, match loading).\n" +
        "WaitNewMs=500\n" +
        "WaitLateMs=2000\n" +
        "; The game resets the upscaler at every scene change and the switch sets it again. 0 = at once (like 1.3).\n" +
        "; If the game crashes while a match loads, try 1500: the picture then uses the game's TAA for that long.\n" +
        "WaitAfterResetMs=0\n";
}

// ---------------------------------------------------------------------------------------------
// The switch: tray icon, hotkeys, on-screen display and the background worker
// ---------------------------------------------------------------------------------------------
public partial class DlssSwitch : Form
{
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const uint BUILTIN_STAMP = 0x6AD922D1;
    static readonly ulong[] BuiltinVtRva = { 0xAEA2A10UL, 0xAEA29E0UL, 0x96CA1C0UL };
    const string WRS_NAME = "WorldRenderSettings";
    const int MAX_TARGETS = 256;         // FC 27 keeps 60+ copies of the settings at times; this is only a sanity limit
    const int CHECK_WINDOW = 0x2E8;      // the part of a settings object that is checked (holds every field the switch uses)
    const int LATE_AFTER_MS = 30000;     // objects found after this time count as "later"
    const int LOG_OBJECTS_MAX = 600;     // object lines per game session
    const int LOG_SCENE_MAX = 400;       // scene change lines per game session
    const int SUMMARY_EVERY_MS = 300000;
    static readonly string[] MainViewFields = { "FinalPostEnable", "SkyRenderEnable", "DistortionEnable" };
    static readonly string[] LogViewFields = { "FinalPostEnable", "SkyRenderEnable", "DistortionEnable", "HalfResEnable", "DynamicEnvmapEnable" };

    // Upscaler families: 0 = NVIDIA DLSS (through Streamline), 1 = AMD FSR 3 (built into the engine, runs on every GPU).
    const int FAM_DLSS = 0, FAM_FSR = 1;
    static readonly string[] DlssNames = { "OFF (game's TAA)", "DLSS Ultra Performance", "DLSS Performance", "DLSS Balanced", "DLSS Quality", "DLAA" };
    static readonly string[] FsrNames = { "OFF (game's TAA)", "FSR 3 Ultra Performance", "FSR 3 Performance", "FSR 3 Balanced", "FSR 3 Quality", "FSR 3 Native AA" };
    static readonly string[] ScaleTxt = { "", "internal 33 %", "internal 50 %", "internal 58 %", "internal 67 %", "internal 100 %" };
    static readonly int[] HotkeyIds = { 100, 101, 102, 103, 104, 105, 110, 106, 111 };     // same order as Config.Vk

    volatile int mode = 5;
    volatile int lastOn = 5;
    volatile int fam = FAM_DLSS;
    volatile bool closing, rescanRequested;
    volatile string state = "waiting for FC 27";
    bool nvidia = true, nvidiaConfirmed = false;
    string gpuText = "unknown";
    string dir, statePath, logPath, cachePath, iniPath;
    Config cfg;
    string osdText = "";
    Font osdFont1, osdFont2;
    System.Windows.Forms.Timer hideTimer;
    MenuForm menu;
    volatile int gamePid;

    NotifyIcon tray;
    MenuItem offItem;
    MenuItem[] dlssItems = new MenuItem[6];
    MenuItem[] fsrItems = new MenuItem[6];
    readonly object setLock = new object();
    readonly object logLock = new object();
    Dictionary<ulong, ulong> targets = new Dictionary<ulong, ulong>();     // object address -> its vtable (verified, written to)
    Dictionary<ulong, Cand> pending = new Dictionary<ulong, Cand>();       // found, waiting for the second look
    Dictionary<ulong, int> strikes = new Dictionary<ulong, int>();         // addresses that failed the second look
    Dictionary<ulong, ulong> sideViews = new Dictionary<ulong, ulong>();   // settings of other views, left alone -> vtable
    long nextSideCheck;
    Dictionary<ulong, bool> vtables = new Dictionary<ulong, bool>();
    List<ulong[]> regions = new List<ulong[]>();
    readonly Stopwatch clock = Stopwatch.StartNew();
    Stopwatch sessionClock = Stopwatch.StartNew();
    ulong procBase;
    List<int> viewOffs = new List<int>();            // MainViewFields offsets (empty = filter off)
    int objectLines;
    volatile bool typesConfirmed, relaxRequested;
    volatile int relaxVotes;

    class Cand { public ulong Vt; public byte[] Snap; public long Seen; public bool Late; }

    // Kinds of objects (v1.4.3). Every engine object holds a pointer to its type data at +8 and a reference count at +0x10.
    // registered = type pointer says WorldRenderSettings and the object is referenced; released (unreferenced) = same
    // type pointer but no reference: a working copy in the memory of a render thread, or an object the game destroyed -
    // such memory is rewritten or reused at any time, and DLSS / FSR 3 work without it; copy = no type pointer at all;
    // other = the type pointer names a different type.
    const int K_LEGACY = -1, K_UNKNOWN = 0, K_LIVE = 1, K_COPY = 2, K_RELEASED = 3, K_OTHER = 4;
    static readonly string[] KindText = { "type not identifiable", "registered", "copy", "not referenced (working copy or released)", "another object type" };
    readonly Dictionary<ulong, int> typeCache = new Dictionary<ulong, int>();   // type pointer -> 1 WorldRenderSettings, -1 another type
    volatile bool exactSeen;             // a registered settings object was identified: the type data works in this game version
    int[] kindCount = new int[5];        // objects per kind at the second look (this game session)
    int sideCount;                       // objects of other views (this game session)
    // upscaler resets by the game (it puts its own value back at every scene change)
    readonly Dictionary<ulong, ApplyGuard> guards = new Dictionary<ulong, ApplyGuard>();
    int failures, confirmed, waiting, failed;
    string result = "checking settings";

    uint lastFsWant = 0xFFFFFFFF, lastUpWant = 0xFFFFFFFF;
    int sceneLines, sceneEvents, sceneObjects;
    long lastResetLog;

    static string ModeName(int f, int m) { return f == FAM_FSR ? FsrNames[m] : DlssNames[m]; }

    public DlssSwitch(string dir)
    {
        this.dir = dir;
        statePath = Path.Combine(dir, "FC27_DLSS_Switch_mode.txt");
        logPath = Path.Combine(dir, "FC27_DLSS_Switch_log.txt");
        cachePath = Path.Combine(dir, "FC27_DLSS_Switch_cache.txt");
        iniPath = Path.Combine(dir, "FC27_DLSS_Switch.ini");
        try { File.WriteAllText(logPath, "FC 27 DLSS Switch v1.4.3  " + DateTime.Now.ToString("s") + Environment.NewLine); } catch { }
        cfg = Config.Load(iniPath, Log);
        DetectGpu();
        int added=FirstRun.Prepare(dir,nvidiaConfirmed,Process.GetProcessesByName("FC27").Length!=0);
        Log("NVIDIA setup: "+added+" new file(s).");
        LoadState();

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(cfg.OsdX, cfg.OsdY);
        BackColor = Ui.Back;
        Opacity = 0.94;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        osdFont1 = Ui.F(12.5f, true);
        osdFont2 = Ui.F(9.5f, false);
        Text = "FC 27 DLSS Switch";

        hideTimer = new System.Windows.Forms.Timer();
        hideTimer.Tick += delegate { hideTimer.Stop(); Visible = false; };

        tray = new NotifyIcon();
        try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
        tray.Text = "FC 27 DLSS Switch";
        ContextMenu cm = new ContextMenu();
        MenuItem title = new MenuItem("FC 27 DLSS Switch v1.4.3");
        title.Enabled = false;
        cm.MenuItems.Add(title);
        MenuItem hint = new MenuItem("Level: " + cfg.KeyText(1) + " to " + cfg.KeyText(5) + ",  on/off: " + cfg.KeyText(0));
        hint.Enabled = false;
        cm.MenuItems.Add(hint);
        cm.MenuItems.Add("-");
        cm.MenuItems.Add("Open menu\t" + cfg.KeyText(8), delegate { ToggleMenu(); });
        cm.MenuItems.Add("-");
        offItem = new MenuItem("Upscaling off (game's TAA)");
        offItem.RadioCheck = true;
        offItem.Click += delegate { SetMode(fam, 0); };
        cm.MenuItems.Add(offItem);
        if (nvidia)
        {
            cm.MenuItems.Add("-");
            for (int i = 1; i <= 5; i++)
            {
                int idx = i;
                MenuItem mi = new MenuItem(DlssNames[i]);
                mi.RadioCheck = true;
                mi.Click += delegate { SetMode(FAM_DLSS, idx); };
                dlssItems[i] = mi;
                cm.MenuItems.Add(mi);
            }
        }
        cm.MenuItems.Add("-");
        for (int i = 1; i <= 5; i++)
        {
            int idx = i;
            MenuItem mi = new MenuItem(FsrNames[i]);
            mi.RadioCheck = true;
            mi.Click += delegate { SetMode(FAM_FSR, idx); };
            fsrItems[i] = mi;
            cm.MenuItems.Add(mi);
        }
        cm.MenuItems.Add("-");
        if (nvidia) cm.MenuItems.Add("Switch DLSS / FSR 3\t" + cfg.KeyText(7), delegate { ToggleFamily(); });
        cm.MenuItems.Add("Show status\t" + cfg.KeyText(6), delegate { ShowStatus(true); });
        cm.MenuItems.Add("Search settings again", delegate { rescanRequested = true; Osd("Searching the graphics settings again ...", 2500, true); });
        cm.MenuItems.Add("Change keys (settings file)", delegate { OpenIni(); });
        cm.MenuItems.Add("-");
        cm.MenuItems.Add("Exit", delegate { closing = true; Close(); });
        tray.ContextMenu = cm;
        tray.DoubleClick += delegate { ToggleMenu(); };
        tray.Visible = true;
        UpdateMenu();
    }

    // DLSS needs an NVIDIA GPU; FSR 3 works everywhere. Unknown hardware gets both options.
    void DetectGpu()
    {
        int nv = -1;
        List<string> names = new List<string>();
        try
        {
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_VideoController"))
            using (ManagementObjectCollection col = searcher.Get())
            {
                nv = 0;
                foreach (ManagementObject o in col)
                {
                    string n = Convert.ToString(o["Name"]);
                    string id = Convert.ToString(o["PNPDeviceID"]);
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                    if ((id ?? "").ToUpperInvariant().Contains("VEN_10DE") || (n ?? "").ToUpperInvariant().Contains("NVIDIA")) nv = 1;
                    o.Dispose();
                }
            }
        }
        catch (Exception ex) { Log("Graphics card not detected: " + ex.Message); nv = -1; }
        gpuText = names.Count > 0 ? string.Join(", ", names.ToArray()) : "unknown";
        if (cfg.Gpu == "nvidia") nv = 1;
        else if (cfg.Gpu == "amd" || cfg.Gpu == "intel" || cfg.Gpu == "other") nv = 0;
        nvidia = nv != 0;
        nvidiaConfirmed = nv == 1;
        Log("Graphics card: " + gpuText + (cfg.Gpu != "auto" ? " (setting: " + cfg.Gpu + ")" : "") + " -> " + (nvidia ? "DLSS and FSR 3" : "FSR 3 only"));
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8000000 | 0x8;   // layered, click-through, tool window, no-activate, topmost
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        string[] what = { "On/Off", "Ultra Performance", "Performance", "Balanced", "Quality", "DLAA / Native AA", "Status", "Switch DLSS/FSR", "Menu" };
        for (int i = 0; i < HotkeyIds.Length; i++)
        {
            if (cfg.Vk[i] == 0) continue;
            if ((HotkeyIds[i] == 106) && !nvidia) continue;
            if (!RegisterHotKey(Handle, HotkeyIds[i], cfg.Mods | 0x4000, cfg.Vk[i]))
                Log("Key " + cfg.KeyText(i) + " (" + what[i] + ") is already used by another program");
        }
        Log("Start OK - " + ModeName(fam, mode) + ", keys " + cfg.KeyText(0) + " .. " + cfg.KeyText(6) + (nvidia ? ", " + cfg.KeyText(7) : "") + ", menu " + cfg.KeyText(8));

    }
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        string keys = cfg.KeyText(8) + " menu  ·  " + cfg.KeyText(0) + " on/off  ·  " + cfg.KeyText(1) + " to " + cfg.KeyText(5) + " Ultra Performance to Native";
        if (nvidia) keys += "\n" + cfg.KeyText(7) + " switch DLSS / FSR 3  ·  " + cfg.KeyText(6) + " status";
        else keys += "  ·  " + cfg.KeyText(6) + " status\n(no NVIDIA graphics card: FSR 3)";
        if (cfg.Controller) keys += "\nController   " + ChordName + "   (hold 0.8 s)";
        Osd("FC 27 DLSS Switch v1.4.3  –  " + ModeName(fam, mode) + "\n" + keys + "\n" + state, 8000, true);
        padTimer.Interval = 250;
        padTimer.Tick += PollPads;
        padTimer.Start();
        Log("Controller: " + (cfg.Controller ? ChordName + ", slot " + cfg.PadSlot + ", focus " + cfg.PadFocus : "off"));
        Thread w = new Thread(Worker);
        w.IsBackground = true;
        w.Start();
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        closing = true;
        padTimer.Stop();
        padTimer.Dispose();
        try { CloseMenu(); } catch { }
        foreach (int id in HotkeyIds) UnregisterHotKey(Handle, id);
        tray.Visible = false;
        base.OnFormClosing(e);
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312)
        {
            int id = m.WParam.ToInt32();
            if (id == 100) SetMode(fam, mode != 0 ? 0 : (lastOn >= 1 && lastOn <= 5 ? lastOn : 5));
            else if (id >= 101 && id <= 105) SetMode(fam, id - 100);
            else if (id == 106) ToggleFamily();
            else if (id == 110) { rescanRequested = true; ShowStatus(true); }
            else if (id == 111) ToggleMenu();

            else if (id >= NavIds[0] && id <= NavIds[NavIds.Length - 1] && MenuOpen)
            {
                if (id == NavIds[4]) CloseMenu(); else menu.Nav(id - NavIds[0]);
            }
        }
        base.WndProc(ref m);
    }

    void ToggleFamily()
    {
        if (!nvidia) { Osd("Without an NVIDIA graphics card only FSR 3 is available.", 3000, true); return; }
        int m = mode != 0 ? mode : (lastOn >= 1 && lastOn <= 5 ? lastOn : 5);
        SetMode(fam == FAM_DLSS ? FAM_FSR : FAM_DLSS, m);
    }
    void SetMode(int f, int m)
    {
        if (m < 0 || m > 5) return;
        if (f != FAM_FSR) f = FAM_DLSS;
        if (!nvidia) f = FAM_FSR;
        if (m > 0) lastOn = m;
    lock (setLock) { fam = f; mode = m; if (gamePid != 0) state = "checking settings"; }

        SaveState();
        Log("Mode -> " + ModeName(f, m));
        UpdateMenu();
        if (MenuOpen) menu.Invalidate();
        else if (hideTimer!=null) { ShowStatus(false); updateOsd = cfg.Osd && state=="checking settings"; }
    }

    void UpdateMenu()
    {
        if (offItem != null) offItem.Checked = mode == 0;
        for (int i = 1; i <= 5; i++)
        {
            if (dlssItems[i] != null) dlssItems[i].Checked = mode == i && fam == FAM_DLSS;
            if (fsrItems[i] != null) fsrItems[i].Checked = mode == i && fam == FAM_FSR;
        }
        try { tray.Text = "FC 27: " + (mode == 0 ? "Upscaling off" : ModeName(fam, mode)); } catch { }
    }
    void LoadState()
    {
        int f = -1;
        try
        {
            string[] p = File.ReadAllText(statePath).Trim().Split(' ');
            int a, b, c;
            if (p.Length > 0 && int.TryParse(p[0], out a) && a >= 0 && a <= 5) mode = a;
            if (p.Length > 1 && int.TryParse(p[1], out b) && b >= 1 && b <= 5) lastOn = b;
            if (p.Length > 2 && int.TryParse(p[2], out c) && (c == FAM_DLSS || c == FAM_FSR)) f = c;
            if (mode > 0) lastOn = mode;
        }
        catch { }
        if (f < 0) f = nvidiaConfirmed ? FAM_DLSS : FAM_FSR;
        if (!nvidia) f = FAM_FSR;
        fam = f;
    }
    void SaveState() { try { File.WriteAllText(statePath, mode + " " + lastOn + " " + fam); } catch { } }
    void OpenIni()
    {
        try { Process.Start("notepad.exe", "\"" + iniPath + "\""); }
        catch (Exception ex) { Log("Editor: " + ex.Message); }
    }

    bool updateOsd;
    void ShowStatus(bool detail)
    {
        int n;
        lock (setLock) n = targets.Count;
        int md = mode;
        string s = ModeName(fam, md) + (md > 0 ? "  (" + ScaleTxt[md] + ")" : "");

        if (n == 0 || !detail) s += "\n" + state;
        else if (detail) s += "\n" + state + "  ·  " + n + " settings objects";
        if (detail && cfg.Controller) s += "\nHold " + ChordName + " for 0.8 s to open the menu";
        Osd(s, detail ? 4000 : 2500, detail);
    }
    void Osd(string text, int ms, bool force)
    {
        if (closing) return;
        if (!cfg.Osd && !force) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action<string, int, bool>(Osd), text, ms, force); } catch { }
            return;
        }
        if (MenuOpen) { menu.Invalidate(); return; }        // the menu shows the state itself
        updateOsd=false;
        osdText = text ?? "";
        ClientSize = MeasureOsd();
        Invalidate();
        Visible = true;
        hideTimer.Stop();
        hideTimer.Interval = ms;
        hideTimer.Start();
    }
    // ---------------- on-screen display ----------------
    Size MeasureOsd()
    {
        float w = 0, h = 0, S = 1f;
        try
        {
            using (Graphics g = CreateGraphics())
            {
                S = g.DpiX / 96f;
                string[] lines = osdText.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    SizeF z = g.MeasureString(lines[i].Length == 0 ? " " : lines[i], i == 0 ? osdFont1 : osdFont2);
                    w = Math.Max(w, z.Width);
                    h += z.Height + (i == 0 && lines.Length > 1 ? 3 * S : 0);
                }
            }
        }
        catch { w = 420; h = 60; }
        return new Size((int)(w + 40 * S), (int)(h + 22 * S));
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        float S = g.DpiX / 96f;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Ui.Back);
        using (SolidBrush b = new SolidBrush(Ui.Accent(fam, mode))) g.FillRectangle(b, 0, 0, 4 * S, ClientSize.Height);
        using (Pen pn = new Pen(Ui.Line)) g.DrawRectangle(pn, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        float y = 11 * S;
        string[] lines = osdText.Split('\n');
        using (SolidBrush b1 = new SolidBrush(Ui.Text), b2 = new SolidBrush(Ui.Dim))
            for (int i = 0; i < lines.Length; i++)
            {
                Font f = i == 0 ? osdFont1 : osdFont2;
                g.DrawString(lines[i], f, i == 0 ? b1 : b2, 20 * S, y);
                y += g.MeasureString(lines[i].Length == 0 ? " " : lines[i], f).Height + (i == 0 ? 3 * S : 0);
            }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PadState
    {
        public uint packet;
        public ushort buttons;
        public byte lt, rt;
        public short x, y, rx, ry;
    }
    [DllImport("xinput1_4.dll", ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint XInputGetState(uint index, out PadState state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);

    readonly PadKeys[] pads = { new PadKeys(), new PadKeys(), new PadKeys(), new PadKeys() };
    readonly long[] nextProbe = new long[4];
    readonly System.Windows.Forms.Timer padTimer = new System.Windows.Forms.Timer();
    int ownerPad = -1;
    bool releaseToClose;
    readonly PadGate[] gates = {new PadGate(),new PadGate(),new PadGate(),new PadGate()};
    readonly FocusRetry retry = new FocusRetry();
    bool controllerOpen, retrySafe;
    Point pointerStart;
    [StructLayout(LayoutKind.Sequential)]
    struct MouseData
    {
        public int dx,dy;
        public uint data,flags,time;
        public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MouseEvent { public uint kind; public MouseData mouse; }
    [StructLayout(LayoutKind.Sequential)]
    struct GuiState
    {
        public uint size, flags;
        public IntPtr active,focus,capture,menuOwner,moveSize,caret;
        public RECT caretRect;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiState info);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point pt);
    [DllImport("user32.dll")] static extern bool GetClipCursor(out RECT r);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll",SetLastError=true)] static extern uint SendInput(uint count,MouseEvent[] events,int size);

    static bool HandsOff()
    {
        foreach (int key in new int[] {1,2,4,5,6,16,17,18,91,92})
            if (GetAsyncKeyState(key)<0) return false;
        return true;
    }
    static int AbsoluteCoord(int pixel,int origin,int size)
    {
        return (int)Math.Min(65535L,((pixel-origin)*65536L+32768L)/size);
    }
    static MouseEvent MoveTo(Point pt, Rectangle desk)
    {
        return new MouseEvent { mouse=new MouseData { flags=0xC001, dx=AbsoluteCoord(pt.X,desk.Left,desk.Width),
            dy=AbsoluteCoord(pt.Y,desk.Top,desk.Height) } };
    }
    static MouseEvent[] TitleEvents(Point title,Point original,Rectangle desk)
    {
        if (!desk.Contains(title) || !desk.Contains(original) || desk.Width>65535 || desk.Height>65535) return null;
        return new MouseEvent[] {MoveTo(title,desk),new MouseEvent {mouse=new MouseData {flags=2}},
            new MouseEvent {mouse=new MouseData {flags=4}}, MoveTo(original,desk)};
    }
    bool ActivateTitle()
    {
        if (!retrySafe || !MenuOpen || !menu.TakesFocus || !controllerOpen || !GameFocused()) return false;
        Point title=menu.PointToScreen(new Point(menu.ClientSize.Width/2,menu.ClientSize.Height/14));
        Rectangle desk=SystemInformation.VirtualScreen;
        MouseEvent[] batch=TitleEvents(title,pointerStart,desk);
        RECT clip;
        if (batch==null || !GetClipCursor(out clip) || !Rectangle.FromLTRB(clip.Left,clip.Top,clip.Right,clip.Bottom).Contains(title)) return false;
        GuiState g=new GuiState {size=(uint)Marshal.SizeOf(typeof(GuiState))};
        if (!GetGUIThreadInfo(0,ref g) || g.active!=returnWindow || g.capture!=IntPtr.Zero ||
            g.menuOwner!=IntPtr.Zero || g.moveSize!=IntPtr.Zero) return false;
        Point current;
        if (!GetCursorPos(out current) || current!=pointerStart || !HandsOff() ||
            GetForegroundWindow()!=returnWindow || WindowFromPoint(title)!=menu.Handle) return false;
        // A single, serial batch targets only the non-interactive header and restores the cursor.
        uint sent=SendInput(4,batch,Marshal.SizeOf(typeof(MouseEvent)));
        Log("Controller title activation: " + sent + "/4 events");
        return sent==4;
    }
    void PadFocusRetry(int i, PadState v, long ms)
    {
        if (!controllerOpen || i!=ownerPad || focusConfirmed || !menu.TakesFocus) return;
        if ((v.buttons & 0x2000)!=0) { CloseMenu(); return; }
        Point current;
        if (!GetCursorPos(out current) || current!=pointerStart || !HandsOff()) retrySafe=false;
        int action=retry.Step(ms,GetForegroundWindow()==returnWindow && GameFocused(),PadFocused,Neutral(v));
        if (action==1) RequestMenuFocus();
        if (action==2 && !ActivateTitle()) Log("Controller title activation skipped (focus or pointer guard)");
        if (action==3)
        {
            Log("Controller focus timed out, closing");
            CloseMenu();
            Osd("Menu focus unavailable  /  Hold " + ChordName + " again",2500,true);
        }
    }

    bool focusConfirmed, askedClick;
    long openedAt;
    static bool Neutral(PadState v)
    {
        return v.buttons==0 && v.lt<=30 && v.rt<=30 &&
            Math.Abs((int)v.x)<=7849 && Math.Abs((int)v.y)<=7849 &&
            Math.Abs((int)v.rx)<=8689 && Math.Abs((int)v.ry)<=8689;
    }
    void RequestMenuFocus()
    {
        if (!MenuOpen || !menu.TakesFocus || PadFocused || !GameFocused()) return;
        bool accepted=SetForegroundWindow(menu.Handle);
        if (PadFocused) { menu.Activate(); menu.Focus(); }
        Log("Menu foreground request returned " + accepted + ", confirmed " + PadFocused);
    }
    bool CheckMenuFocus(long now)
    {
        if (!MenuOpen || !menu.TakesFocus) return true;
        if (PadFocused)
        {
            if (!focusConfirmed)
            {
                retry.Start(0,false);
                focusConfirmed=true;
                Log("Menu foreground confirmed after " + (now-openedAt) + " ms");
                menu.Invalidate();
            }
            return true;
        }
        if (focusConfirmed || (controllerOpen && GetForegroundWindow()!=returnWindow))
        {
            Log("Menu lost foreground, closing without taking focus back");
            CloseMenu();
            return false;
        }
        if (!controllerOpen && now-openedAt >= 350 && !askedClick)
        {
            askedClick=true;
            Log("Controller navigation locked. Click the menu title to focus.");
            menu.Invalidate();
        }
        return false;
    }
    bool hadGameFocus;
    IntPtr returnWindow;
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    bool PadFocused { get { return MenuOpen && menu.TakesFocus && GetForegroundWindow()==menu.Handle; } }
    bool GameFocused()
    {
        uint pid;
        return gamePid > 0 && GetWindowThreadProcessId(GetForegroundWindow(),out pid) != 0 && pid == gamePid;
    }
    bool Chord(PadState v)
    {
        return v.lt >= 205 && v.rt >= 205 && v.buttons == (cfg.PadBumpers ? 0x300 : 0x20);
    }
    string ChordName { get { return cfg.PadBumpers ? "LT + RT + LB + RB" : "LT + RT + View"; } }
    void PollPads(object sender, EventArgs args)
    {
        if (closing) return;
        if (updateOsd && Visible && state!="checking settings") ShowStatus(false);
        bool focused = GameFocused() || (gamePid > 0 && PadFocused);
        if (!focused)
        {
            if (hadGameFocus || (MenuOpen && menu.TakesFocus))
            {
                foreach (PadKeys k in pads) k.Reset();
                if (MenuOpen) CloseMenu();
            }
            hadGameFocus = false;
            if (padTimer.Interval != 250) padTimer.Interval = 250;
            return;
        }
        hadGameFocus = true;
        if (!cfg.Controller) return;
        if (padTimer.Interval != 25) padTimer.Interval = 25;
        long ms = clock.ElapsedMilliseconds;
        bool foregroundOK=CheckMenuFocus(ms);
        if (!foregroundOK && !MenuOpen) return;
        for (int i=0; i<4; i++)
        {
            if (cfg.PadSlot != 0 && cfg.PadSlot != i+1 || ms < nextProbe[i]) continue;
            PadState v;
            uint err;
            try { err = XInputGetState((uint)i, out v); }
            catch (Exception ex) { cfg.Controller=false; Log("Controller disabled: " + ex.Message); return; }
            if (err != 0)
            {
                nextProbe[i]=ms+1500;
                pads[i].Reset(); gates[i].Reset();
                if (ownerPad==i) { Log("Controller disconnected"); CloseMenu(); }
                continue;
            }
            if (ownerPad >= 0 && ownerPad != i) { pads[i].Reset(); continue; }
            if (MenuOpen)
            {
                // A background overlay must never consume the same navigation as the game.
                bool allowed = !cfg.PadFocus || (menu.TakesFocus && foregroundOK && PadFocused);
                if (!allowed)
                {
                    PadFocusRetry(i,v,ms);
                    gates[i].Reset();
                    pads[i].Reset();
                    continue;
                }
                bool wasReady=gates[i].Ready;
                bool ready=gates[i].Step(ms,allowed,Neutral(v),releaseToClose);
                if (releaseToClose)
                {
                    if (ready) { Log("Controller released, returning to game"); CloseMenu(); }
                    break;
                }
                if (!ready) continue;
                if (!wasReady)
                {
                    Log("Pad " + (i+1) + " ready. Foreground=" + PadFocused);
                    menu.Invalidate();
                }
            }
            int action = pads[i].Step(ms,Chord(v),v.buttons,v.x,v.y,MenuOpen);
            if (action < 0) continue;
            if (MenuOpen && cfg.PadFocus && !PadFocused) { CloseMenu(); break; }
            if (action == 6)
            {
                if (MenuOpen) { ownerPad=i; releaseToClose=true; }
                else { ToggleMenu(true); if (!MenuOpen) break; ownerPad=i; menu.BeginPad(); Log("Menu opened by controller " + (i+1)); }
            }
            else if (MenuOpen)
            {
                ownerPad=i;
                if (action==5) { releaseToClose=true; menu.Invalidate(); }
                else if (action==4) { Log("Pad confirm, menu foreground=" + PadFocused); menu.ConfirmPad(); }
                else menu.MovePad(action);
            }
            break;
        }
    }

    // ---------------- menu ----------------
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool ClipCursor(IntPtr rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    // While the menu is open these keys belong to it (without modifier): Up, Down, Left, Right, Esc.
    static readonly int[] NavIds = { 120, 121, 122, 123, 124 };
    static readonly uint[] NavVk = { 0x26, 0x28, 0x25, 0x27, 0x1B };
    bool MenuOpen { get { return menu != null && menu.Visible; } }

    void ToggleMenu(bool fromPad = false)
    {
        if (closing) return;
        if (MenuOpen) { CloseMenu(); return; }
        bool focus = cfg.Controller && cfg.PadFocus && GameFocused();
        if (fromPad && cfg.PadFocus && !focus) return;
        controllerOpen=fromPad && focus && cfg.ControllerTitleClick;
        openedAt=clock.ElapsedMilliseconds;
        retry.Start(openedAt,controllerOpen);
        askedClick=focusConfirmed=false;
        foreach(PadGate g in gates) g.Reset();
        returnWindow = focus ? GetForegroundWindow() : IntPtr.Zero;
        if (menu != null && menu.TakesFocus != focus) { menu.Dispose(); menu = null; }
        if (menu == null) menu = new MenuForm(this,focus);
        hideTimer.Stop();
        Visible = false;
        menu.Open(GameRect());
        retrySafe=controllerOpen && GetCursorPos(out pointerStart) && HandsOff();
        if (focus)
        {
            RequestMenuFocus();
            CheckMenuFocus(clock.ElapsedMilliseconds);
        }
        for (int i = 0; i < NavIds.Length; i++)
            if (!RegisterHotKey(Handle, NavIds[i], 0, NavVk[i]))
                Log("Menu key unavailable: " + ((Keys)NavVk[i]).ToString());
        try { ClipCursor(IntPtr.Zero); } catch { }      // free the mouse pointer if the game has locked it
    }
    void CloseMenu()
    {
        if (menu == null || !menu.Visible) return;
        bool restore = PadFocused && returnWindow != IntPtr.Zero;
        ownerPad = -1; releaseToClose = false;
        retrySafe=controllerOpen=false; retry.Start(0,false);
        focusConfirmed=askedClick=false;
        foreach(PadGate g in gates) g.Reset();
        menu.CloseMenu();
        if (restore)
        {
            uint pid;
            if (GetWindowThreadProcessId(returnWindow,out pid) != 0 && pid==gamePid) SetForegroundWindow(returnWindow);
        }
        returnWindow = IntPtr.Zero;
        foreach (int id in NavIds) { try { UnregisterHotKey(Handle, id); } catch { } }
    }
    // Position and size of the game's picture on the screen (empty if the game is not running or minimised).
    Rectangle GameRect()
    {
        try
        {
            int pid = gamePid;
            if (pid > 0)
                using (Process x = Process.GetProcessById(pid))
                {
                    IntPtr h = x.MainWindowHandle;
                    RECT r;
                    POINT pt = new POINT();
                    if (h != IntPtr.Zero && GetClientRect(h, out r) && ClientToScreen(h, ref pt) && r.Right >= 640 && r.Bottom >= 360)
                        return new Rectangle(pt.X, pt.Y, r.Right, r.Bottom);
                }
        }
        catch { }
        return Rectangle.Empty;
    }
    // For previews and tests: the menu as a picture.
    Bitmap PreviewMenu(float dpi, Size game, int hotRow, int hotIdx)
    {
        if (menu == null) menu = new MenuForm(this);
        return menu.Snapshot(dpi, game, hotRow, hotIdx);
    }

    static class Ui
    {
        public static readonly Color Back = Color.FromArgb(15, 20, 27);
        public static readonly Color Panel = Color.FromArgb(30, 39, 51);
        public static readonly Color PanelHot = Color.FromArgb(44, 48, 58);
        public static readonly Color Line = Color.FromArgb(54, 59, 70);
        public static readonly Color Text = Color.FromArgb(240, 242, 246);
        public static readonly Color Dim = Color.FromArgb(180, 191, 204);
        public static readonly Color Faint = Color.FromArgb(92, 99, 112);
        public static readonly Color Nvidia = Color.FromArgb(158, 232, 65);
        public static readonly Color Amd = Color.FromArgb(255, 115, 93);
        public static readonly Color Off = Color.FromArgb(124, 132, 146);
        public static readonly Color Warn = Color.FromArgb(232, 176, 58);
        public static readonly Color Intel = Color.FromArgb(0, 134, 216);
        public static Color Accent(int fam, int mode) { return mode == 0 ? Off : fam == FAM_FSR ? Amd : Nvidia; }
        public static Color OnAccent(Color c) { return c.R * 0.299 + c.G * 0.587 + c.B * 0.114 > 135 ? Color.FromArgb(14, 18, 10) : Color.White; }
        public static Font F(float pt, bool bold)
        {
            try { return new Font("Segoe UI", pt, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point); }
            catch { return new Font(FontFamily.GenericSansSerif, pt, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Point); }
        }
        public static GraphicsPath Round(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // Pad-opened menus can take foreground focus. Keyboard-opened menus remain non-activating.

    class MenuForm : Form
    {
        readonly DlssSwitch sw;
        float S = 1f;
        const int W0 = 580;                                  // width at 100 % display scaling
        const int ROW_UP = 0, ROW_RES = 1;
        int focusRow = ROW_RES, hotRow = -1, hotIdx = -1;
        RectangleF[] upR = new RectangleF[3], resR = new RectangleF[5];
        RectangleF closeR;
        float height;
        Size game;
        Font fTitle, fLabel, fSeg, fSmall, fValue;
        System.Windows.Forms.Timer refresh;
        static readonly float[] Factor = { 0f, 1f / 3f, 0.5f, 0.58f, 2f / 3f, 1f };
        static readonly string[] Pct = { "", "33 %", "50 %", "58 %", "67 %", "100 %" };
        static readonly string[] ResName = { "", "Ultra Perf.", "Performance", "Balanced", "Quality", "DLAA" };

        public readonly bool TakesFocus;
        public MenuForm(DlssSwitch owner, bool focus = false)
        {
            TakesFocus = focus;
            sw = owner;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = focus;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Ui.Back;
            Opacity = 0.97;
            Text = "FC 27 DLSS Mod";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            fTitle = Ui.F(14f, true); fLabel = Ui.F(9f, true); fSeg = Ui.F(9.5f, true); fSmall = Ui.F(8.5f, false); fValue = Ui.F(10f, false);
            try { using (Graphics g = CreateGraphics()) S = g.DpiX / 96f; } catch { S = 1f; }
            DoLayout();
            ClientSize = new Size((int)(W0 * S), (int)height);
            refresh = new System.Windows.Forms.Timer();
            refresh.Interval = 500;
            refresh.Tick += delegate
            {
                Rectangle r = sw.GameRect();
                game = r.Size;

                Invalidate();
            };
        }
        protected override bool ShowWithoutActivation { get { return !TakesFocus; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= (TakesFocus ? 0x40000 : 0x8000080) | 0x8;        // tool window, optional focus, topmost
                return cp;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }     // rounded corners on Windows 11
        }
        protected override void WndProc(ref Message m)
        {
            if (!TakesFocus && m.Msg == 0x21) { m.Result = (IntPtr)3; return; }     // a click must not take the focus away from the game
            base.WndProc(ref m);
        }

        public void Open(Rectangle gameRect)
        {
            game = gameRect.Size;
            Rectangle area = gameRect;
            if (area.IsEmpty) { try { area = Screen.PrimaryScreen.Bounds; } catch { area = new Rectangle(0, 0, 1920, 1080); } }
            padMode=false; focusRow = ROW_RES; hotRow = -1; hotIdx = -1;

            Location = new Point(area.Left + (int)(56 * S), area.Top + Math.Max(0, (area.Height - Height) / 2));
            Show();
            try { SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10); } catch { }      // topmost, no move, no size, no activation
            refresh.Start();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (refresh!=null) refresh.Dispose();
                foreach(Font f in new Font[] {fTitle,fLabel,fSeg,fSmall,fValue}) if(f!=null) f.Dispose(); }
            base.Dispose(disposing);
        }
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason==CloseReason.UserClosing) { e.Cancel=true; sw.CloseMenu(); return; }
            base.OnFormClosing(e);
        }
        public void CloseMenu()
        {
            refresh.Stop();
            Hide();
        }

        void DoLayout()
        {
            float pad = 26 * S, w = W0 * S - 2 * pad, gap = 6 * S;
            closeR = new RectangleF(W0 * S - pad - 26 * S, 18 * S, 30 * S, 30 * S);
            float y = 106 * S;
            float sw3 = (w - 2 * gap) / 3;
            for (int i = 0; i < 3; i++) upR[i] = new RectangleF(pad + i * (sw3 + gap), y + 24 * S, sw3, 40 * S);
            y += 24 * S + 40 * S + 26 * S;
            float sw5 = (w - 4 * gap) / 5;
            for (int i = 0; i < 5; i++) resR[i] = new RectangleF(pad + i * (sw5 + gap), y + 24 * S, sw5, 54 * S);
            y += 24 * S + 54 * S + 26 * S;

            height = y + 100 * S;
        }
        public Bitmap Snapshot(float dpi, Size gameSize, int hRow, int hIdx)
        {
            float old = S;
            S = dpi / 96f;
            game = gameSize; hotRow = hRow; hotIdx = hIdx;
            DoLayout();
            Bitmap bmp = new Bitmap((int)(W0 * S), (int)height);
            bmp.SetResolution(dpi, dpi);
            using (Graphics g = Graphics.FromImage(bmp)) Render(g);
            S = old; hotRow = -1; hotIdx = -1;
            DoLayout();
            return bmp;
        }
        protected override void OnPaint(PaintEventArgs e) { Render(e.Graphics); }

        static void Txt(Graphics g, string s, Font f, Color c, float x, float y) { using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, x, y); }
        static void TxtIn(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h)
        {
            using (SolidBrush b = new SolidBrush(c))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = h; sf.LineAlignment = StringAlignment.Center; sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(s, f, b, r, sf);
            }
        }
        void Seg(Graphics g, RectangleF r, string a, string b2, bool sel, bool hot, bool enabled, Color acc)
        {
            using (GraphicsPath p = Ui.Round(r, 7 * S))
            {
                Color fill = sel ? acc : hot && enabled ? Ui.PanelHot : Ui.Panel;
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, p);
                if (!sel) using (Pen pn = new Pen(hot && enabled ? Ui.Dim : Ui.Line, 1f)) g.DrawPath(pn, p);
            }
            Color c1 = sel ? Ui.OnAccent(acc) : enabled ? Ui.Text : Ui.Faint;
            Color c2 = sel ? Ui.OnAccent(acc) : enabled ? Ui.Dim : Ui.Faint;
            if (b2 == null) TxtIn(g, a, fSeg, c1, r, StringAlignment.Center);
            else
            {
                TxtIn(g, a, fSeg, c1, new RectangleF(r.X, r.Y + 7 * S, r.Width, r.Height / 2 - 4 * S), StringAlignment.Center);
                TxtIn(g, b2, fSmall, c2, new RectangleF(r.X, r.Y + r.Height / 2 - 1 * S, r.Width, r.Height / 2 - 6 * S), StringAlignment.Center);
            }
        }
        void Head(Graphics g, string s, int row, float y, string value)
        {
            float pad = 26 * S, w = W0 * S - 2 * pad;
            bool f = focusRow == row;
            if (f) using (SolidBrush b = new SolidBrush(Ui.Accent(sw.fam, sw.mode))) g.FillRectangle(b, pad - 12 * S, y + 3 * S, 3 * S, 11 * S);
            Txt(g, s, fLabel, f ? Ui.Text : Ui.Dim, pad - 2 * S, y);
            if (value != null) TxtIn(g, value, fValue, Ui.Text, new RectangleF(pad, y - 7 * S, w, 24 * S), StringAlignment.Far);
        }

        void Render(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int md = sw.mode, fm = sw.fam;
            bool nv = sw.nvidia;
            Color acc = Ui.Accent(fm, md);
            float pad = 26 * S, wAll = W0 * S, w = wAll - 2 * pad;
            g.Clear(Ui.Back);
            using (SolidBrush b = new SolidBrush(acc)) g.FillRectangle(b, 0, 0, 4 * S, height);

            // Match status belongs to the applied selection, never to the cursor.
            for (int k=0;k<3;k++)
            {
                float x=pad+k*7*S;
                using(SolidBrush b=new SolidBrush(Color.FromArgb(110+70*k,acc)))
                    g.FillPolygon(b,new PointF[]{new PointF(x,39*S),new PointF(x+5*S,39*S),new PointF(x+12*S,21*S),new PointF(x+7*S,21*S)});
            }
            Txt(g,"FC 27  /  DLSS Switch",fTitle,Ui.Text,pad+34*S,15*S);
            Txt(g,"v1.4.3",fSmall,Ui.Dim,pad+w-78*S,22*S);
            string st=sw.state;
            bool active=st=="settings verified";
            Color lamp=active ? acc : st.Contains("waiting") || md==0 ? Ui.Dim : Ui.Warn;
            using(SolidBrush b=new SolidBrush(lamp)) g.FillEllipse(b,pad,60*S,8*S,8*S);
            Txt(g,char.ToUpper(st[0])+st.Substring(1),fValue,Ui.Dim,pad+14*S,54*S);
            string tag=md==0 ? "Game TAA" : ModeName(fm,md);
            if(st.Length<38) TxtIn(g,tag,fSeg,acc,new RectangleF(pad,49*S,w,28*S),StringAlignment.Far);
            using(Pen p=new Pen(hotRow==9 ? Ui.Text : Ui.Dim,1.7f*S))
            {
                float x=closeR.X+closeR.Width/2,y=closeR.Y+closeR.Height/2;
                g.DrawLine(p,x-5*S,y-5*S,x+5*S,y+5*S);
                g.DrawLine(p,x+5*S,y-5*S,x-5*S,y+5*S);
            }
            using(Pen pen=new Pen(Ui.Line)) g.DrawLine(pen,pad,87*S,pad+w,87*S);

            // upscaler
            Head(g, "UPSCALER", ROW_UP, upR[0].Y - 24 * S, null);
            Seg(g, upR[0], "NVIDIA DLSS", null, md != 0 && fm == FAM_DLSS, hotRow == ROW_UP && hotIdx == 0, nv, Ui.Nvidia);
            Seg(g, upR[1], "AMD FSR 3", null, md != 0 && fm == FAM_FSR, hotRow == ROW_UP && hotIdx == 1, true, Ui.Amd);
            Seg(g, upR[2], "Off  /  Game TAA", null, md == 0, hotRow == ROW_UP && hotIdx == 2, true, Ui.Off);

            // render resolution
            string val;
            if (md == 0) val = "Game controlled";
            else if (game.IsEmpty) val = Pct[md] + " of the screen resolution";
            else val = (int)Math.Round(game.Width * Factor[md]) + " × " + (int)Math.Round(game.Height * Factor[md]) + "  ·  " + Pct[md];
            Head(g, "QUALITY", ROW_RES, resR[0].Y - 24 * S, md==0 ? val : "Est.  " + val);
            for (int i = 1; i <= 5; i++)
                Seg(g, resR[i - 1], i == 5 && fm == FAM_FSR ? "Native AA" : ResName[i], Pct[i], md == i, hotRow == ROW_RES && hotIdx == i - 1, true, acc);

            bool locked=TakesFocus && (!sw.focusConfirmed || sw.releaseToClose ||
                (sw.ownerPad>=0 && !sw.gates[sw.ownerPad].Ready));
            if (padMode && !locked)
            {
                RectangleF cursor = focusRow==ROW_UP ? upR[padIndex] : resR[padIndex];
                cursor.Inflate(2.5f*S,2.5f*S);
                using (GraphicsPath path=Ui.Round(cursor,9*S))
                using (Pen pen=new Pen(Ui.Text,2*S)) g.DrawPath(pen,path);
            }
            float fy=height-84*S;
            using(Pen pen=new Pen(Ui.Line)) g.DrawLine(pen,pad,fy,pad+w,fy);
            if (locked)
            {
                string hint = !sw.focusConfirmed && sw.controllerOpen ? "Release all buttons and center both sticks" : !sw.focusConfirmed ? (sw.askedClick ? "Click the menu title to enable controller input" : "Waiting for menu focus") :
                    sw.releaseToClose ? "Release the controller to return to FC 27" : "Release all buttons and center both sticks";
                Txt(g,hint,fSeg,Ui.Warn,pad-2*S,fy+14*S);
                Txt(g,"Controller navigation paused",fSmall,Ui.Dim,pad-2*S,fy+48*S);
            }
            else if (sw.cfg.Controller)
            {
                Txt(g,"Left stick / D-pad",fSeg,Ui.Text,pad-2*S,fy+14*S);
                for (int k=0;k<2;k++)
                {
                    float x=pad+(k==0 ? 175 : 300)*S;
                    RectangleF r=new RectangleF(x,fy+12*S,22*S,22*S);
                    using(SolidBrush b=new SolidBrush(k==0 ? Ui.Nvidia : Ui.Amd)) g.FillEllipse(b,r);
                    TxtIn(g,k==0 ? "A" : "B",fSeg,Ui.Back,r,StringAlignment.Center);
                    Txt(g,k==0 ? "Apply" : "Close",fSeg,Ui.Text,x+29*S,fy+14*S);
                }
                Txt(g,"Hold " + sw.ChordName + "   /   0.8 s",fSmall,Ui.Dim,pad-2*S,fy+48*S);
            }
            else Txt(g,"Arrow keys to select and change",fSeg,Ui.Text,pad-2*S,fy+14*S);
            TxtIn(g,sw.cfg.KeyText(8)+"  /  Esc    Close",fSmall,Ui.Dim,new RectangleF(pad,fy+41*S,w,28*S),StringAlignment.Far);
        }

        // ---- mouse ----
        void Hit(PointF pt, out int row, out int idx)
        {
            row = -1; idx = -1;
            if (closeR.Contains(pt)) { row = 9; idx = 0; return; }
            for (int i = 0; i < 3; i++) if (upR[i].Contains(pt)) { row = ROW_UP; idx = i; return; }
            for (int i = 0; i < 5; i++) if (resR[i].Contains(pt)) { row = ROW_RES; idx = i; return; }

        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int r, i;
            Hit(new PointF(e.X, e.Y), out r, out i);
            if (r != hotRow || i != hotIdx) { hotRow = r; hotIdx = i; Invalidate(); }
            Cursor = r >= 0 ? Cursors.Hand : Cursors.Default;
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hotRow != -1) { hotRow = -1; hotIdx = -1; Invalidate(); }
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int r, i;
            Hit(new PointF(e.X, e.Y), out r, out i);
            if (r == 9) { sw.CloseMenu(); return; }
            if (TakesFocus && !sw.focusConfirmed)
            {
                sw.RequestMenuFocus();
                sw.CheckMenuFocus(sw.clock.ElapsedMilliseconds);
                return;
            }
            padMode=false;
            if (r >= 0) focusRow = r;
            if (r == ROW_UP) PickUpscaler(i);
            else if (r == ROW_RES) sw.SetMode(sw.fam, i + 1);

            Invalidate();
        }
        void PickUpscaler(int i)
        {
            int on = sw.mode != 0 ? sw.mode : (sw.lastOn >= 1 && sw.lastOn <= 5 ? sw.lastOn : 5);
            if (i == 0) { if (sw.nvidia) sw.SetMode(FAM_DLSS, on); }
            else if (i == 1) sw.SetMode(FAM_FSR, on);
            else sw.SetMode(sw.fam, 0);
        }

        // ---- keyboard (sent by the switch): 0 up, 1 down, 2 left, 3 right ----
        bool padMode;
        int padIndex;
        int Current(int row)
        {
            if (row==ROW_UP) return sw.mode==0 ? 2 : sw.fam==FAM_FSR ? 1 : 0;
            return Math.Max(0,Math.Min(4,(sw.mode>0 ? sw.mode : sw.lastOn)-1));
        }
        public void BeginPad()
        {
            padMode=true; focusRow=sw.mode==0 ? ROW_UP : ROW_RES;
            padIndex=Current(focusRow); hotRow=-1; Invalidate();
        }
        public void MovePad(int dir)
        {
            if (!padMode) BeginPad();
            if (dir<2)
            {
                if (focusRow!=dir) { focusRow=dir; padIndex=Current(dir); }
            }
            else padIndex=Math.Max(focusRow==ROW_UP && !sw.nvidia ? 1 : 0,
                Math.Min(focusRow==ROW_UP ? 2 : 4,padIndex+(dir==3 ? 1 : -1)));
            Invalidate();
        }
        public void ConfirmPad()
        {
            if (!padMode) BeginPad();
            if (focusRow==ROW_UP) PickUpscaler(padIndex);
            else sw.SetMode(sw.fam,padIndex+1);
            Invalidate();
        }
        public void Nav(int key)
        {
            padMode=false;
            if (key == 0) focusRow = Math.Max(ROW_UP, focusRow - 1);
            else if (key == 1) focusRow = Math.Min(ROW_RES, focusRow + 1);
            else if (key == 2 || key == 3)
            {
                int d = key == 2 ? -1 : 1;
                if (focusRow == ROW_UP)
                {
                    int cur = sw.mode == 0 ? 2 : sw.fam == FAM_FSR ? 1 : 0;
                    int nx = Math.Max(sw.nvidia ? 0 : 1, Math.Min(2, cur + d));
                    if (nx != cur) PickUpscaler(nx);
                }
                else if (focusRow == ROW_RES)
                {
                    if (sw.mode == 0) { if (d > 0) sw.SetMode(sw.fam, sw.lastOn >= 1 && sw.lastOn <= 5 ? sw.lastOn : 5); }
                    else sw.SetMode(sw.fam, Math.Max(1, Math.Min(5, sw.mode + d)));
                }

            }
            Invalidate();
        }
    }

    void Log(string s)
    {
        lock (logLock)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine); } catch { }
        }
    }

    // ---------------- cache of the object types found (per game build) ----------------
    // Only the types are remembered. Object addresses from an earlier game session are never reused:
    // in a new session the same address can belong to something completely different.
    void LoadCache(uint stamp, List<ulong> vtRva)
    {
        try
        {
            if (!File.Exists(cachePath)) return;
            bool match = false;
            foreach (string l in File.ReadAllLines(cachePath))
            {
                int eq = l.IndexOf('=');
                if (eq <= 0) continue;
                string k = l.Substring(0, eq).Trim();
                string v = l.Substring(eq + 1).Trim();
                if (k == "stamp") match = v.Equals(stamp.ToString("X8"), StringComparison.OrdinalIgnoreCase);
                else if (match && k == "vt") ParseHexList(v, vtRva);
            }
        }
        catch (Exception ex) { Log("Cache: " + ex.Message); }
    }
    static void ParseHexList(string v, List<ulong> dst)
    {
        foreach (string s in v.Split(','))
        {
            ulong x;
            if (ulong.TryParse(s.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out x) && x != 0 && !dst.Contains(x)) dst.Add(x);
        }
    }
    void SaveCache(uint stamp, ulong imgBase)
    {
        List<string> vt = new List<string>();
        int n;
        lock (setLock)
        {
            foreach (ulong v in vtables.Keys) if (v > imgBase) vt.Add((v - imgBase).ToString("X"));
            n = targets.Count;
        }
        if (vt.Count == 0 || n == 0) return;
        try
        {
            File.WriteAllText(cachePath, "stamp=" + stamp.ToString("X8") + "\r\nvt=" + string.Join(",", vt.ToArray()) + "\r\n");
        }
        catch { }
    }

    // ---------------- memory side ----------------
    static uint U32(byte[] b, int o) { return BitConverter.ToUInt32(b, o); }
    static ulong U64(byte[] b, int o) { return BitConverter.ToUInt64(b, o); }

    // full = all committed writable memory; otherwise only the regions where objects were found before.
    // Objects found here are only candidates: Promote() looks at them a second time before anything is written.
    int Scan(Proc p, WrsLayout L, bool full, bool structural, int[] stat)
    {
        int found = 0;
        int ov = L.Size + 16;
        const int CH = 8 << 20;
        byte[] buf = new byte[CH + ov];
        Dictionary<ulong, bool> vt;
        lock (setLock) vt = new Dictionary<ulong, bool>(vtables);
        List<ulong[]> work = new List<ulong[]>();
        if (!full) { lock (setLock) work.AddRange(regions); }
        else
        {
            ulong addr = 0x10000;
            Proc.MBI m;
            while (!closing && addr < 0x7FFFFFFF0000UL && p.Query(addr, out m))
            {
                ulong next = m.BaseAddress + m.RegionSize;
                bool rw = (m.Protect & 0x04) != 0 || (m.Protect & 0x08) != 0 || (m.Protect & 0x40) != 0;
                // skip guard pages and uncached / write-combined memory (graphics driver mappings)
                if (m.State == 0x1000 && rw && (m.Protect & 0x700) == 0) work.Add(new ulong[] { m.BaseAddress, m.RegionSize });
                if (next <= addr) break;
                addr = next;
            }
        }
        foreach (ulong[] r in work)
        {
            if (closing || !p.Alive()) break;
            int before = found;
            for (ulong off = 0; off < r[1] && !closing; off += CH)
            {
                int want = (int)Math.Min((ulong)(CH + ov), r[1] - off);
                int g = p.ReadInto(r[0] + off, buf, want);
                if (g <= 0) continue;
                int lim = Math.Min(g, CH);
                for (int i = 0; i + 8 <= lim; i += 8)
                {
                    ulong q = BitConverter.ToUInt64(buf, i);
                    if (structural) { if (!p.InImage(q)) continue; }
                    else if (!vt.ContainsKey(q)) continue;
                    ulong o = r[0] + off + (ulong)i;
                    byte[] src = buf;
                    int at = i;
                    if (i + L.Size > g) { src = p.Read(o, L.Size); at = 0; }
                    int w = L.Why(src, at, p);
                    if (!structural) stat[w]++;
                    if (w != WrsLayout.WHY_OK) continue;
                    lock (setLock)
                    {
                        int k;
                        if (targets.ContainsKey(o) || pending.ContainsKey(o) || (strikes.TryGetValue(o, out k) && k >= 3)) continue;
                        Cand c = new Cand();
                        c.Vt = q;
                        c.Snap = new byte[L.Size];
                        Buffer.BlockCopy(src, at, c.Snap, 0, L.Size);
                        c.Seen = clock.ElapsedMilliseconds;
                        c.Late = sessionClock.ElapsedMilliseconds >= LATE_AFTER_MS;
                        pending[o] = c;
                        found++;
                    }
                }
                Thread.Sleep(0);
            }
            if (full && found > before)
            {
                lock (setLock)
                {
                    bool known = false;
                    foreach (ulong[] x in regions) if (x[0] == r[0]) known = true;
                    if (!known) regions.Add(r);
                }
            }
        }
        return found;
    }

    void ScanJob(Proc p, WrsLayout L, bool full)
    {
        try
        {
            Stopwatch sw = Stopwatch.StartNew();
            bool structural;
            lock (setLock) structural = vtables.Count == 0;
            if (structural && (!L.Strong || L.Bools.Count < 40))
            {
                Log("Structural search not possible (too few known fields)");
                return;
            }
            int[] stat = new int[6];
            int n = Scan(p, L, full, structural, stat);
            if (full)
            {
                StringBuilder s = new StringBuilder();
                s.Append(structural ? "Structural search: " : "Search: ").Append(n).Append(" new candidates in ").Append(sw.ElapsedMilliseconds).Append(" ms");
                if (!structural)
                {
                    int all = 0;
                    foreach (int x in stat) all += x;
                    s.Append(" (").Append(all).Append(" objects of a known type");
                    for (int i = 1; i < stat.Length; i++) if (stat[i] > 0) s.Append(", ").Append(stat[i]).Append(" wrong ").Append(WrsLayout.WhyText[i]);
                    s.Append(")");
                }
                Log(s.ToString());
                // Objects of the confirmed type exist, but in two searches in a row none passes the field checks:
                // the field data does not describe this game build correctly. Fall back to the basic checks
                // (plus pointer guard and second look) for the confirmed type only.
                int have;
                lock (setLock) have = targets.Count + pending.Count;
                if (!structural && L.Strong && typesConfirmed && have == 0 && stat[WrsLayout.WHY_OK] == 0 &&
                    stat[WrsLayout.WHY_ENUM] + stat[WrsLayout.WHY_FLAG] + stat[WrsLayout.WHY_FLOAT] > 0)
                {
                    if (++relaxVotes >= 2) relaxRequested = true;
                }
                else relaxVotes = 0;
            }
            if (structural && n > 0)
            {
                Dictionary<ulong, bool> seen = new Dictionary<ulong, bool>();
                List<Cand> cands;
                lock (setLock) { cands = new List<Cand>(pending.Values); foreach (Cand c in cands) seen[c.Vt] = true; }
                bool conf;
                Dictionary<ulong, bool> ok = null;
                if (cfg.ExactTypes)
                {
                    // v1.4.3: a candidate whose own type pointer says WorldRenderSettings confirms its type exactly
                    Dictionary<ulong, bool> live = new Dictionary<ulong, bool>();
                    foreach (Cand c in cands) if (KindOf(p, c.Snap) == K_LIVE) live[c.Vt] = true;
                    lock (setLock)
                    {
                        if (live.Count > 0) exactSeen = true;
                        if (exactSeen) foreach (ulong v in vtables.Keys) live[v] = true;     // types of objects accepted in the meantime
                    }
                    if (exactSeen && live.Count > 0)
                    {
                        ok = live;
                        List<string> names = new List<string>();
                        foreach (ulong v in live.Keys) names.Add("0x" + (v - p.Base).ToString("X"));
                        names.Sort();
                        Log("Object types confirmed by the engine's type data: " + string.Join(", ", names.ToArray()) +
                            (seen.Count > live.Count ? " (" + seen.Count + " types among the candidates)" : ""));
                    }
                }
                if (ok == null)
                {
                    ok = AcceptTypes(p, L, new List<ulong>(seen.Keys), out conf);
                    if (conf) typesConfirmed = true;
                }
                lock (setLock)
                {
                    foreach (ulong v in ok.Keys) vtables[v] = true;
                    List<ulong> drop = new List<ulong>();
                    foreach (KeyValuePair<ulong, Cand> kv in pending) if (!ok.ContainsKey(kv.Value.Vt)) drop.Add(kv.Key);
                    foreach (ulong o in drop) pending.Remove(o);
                }
            }
        }
        catch (Exception ex) { Log("Search: " + ex.Message); }
    }

    // ---------------- identifying the object type through the engine's type data ----------------
    static ulong PQ(Proc p, ulong a) { byte[] b = p.Read(a, 8); return b == null ? 0 : BitConverter.ToUInt64(b, 0); }
    static string PStr(Proc p, ulong a)
    {
        if (!p.InImage(a)) return null;
        byte[] b = p.Read(a, 96);
        if (b == null) return null;
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] == 0) return i > 0 ? Encoding.ASCII.GetString(b, 0, i) : null;
            if (b[i] < 0x20 || b[i] > 0x7E) return null;
        }
        return null;
    }
    // Names of a type and its base types (type info +0 -> member info; member info +0 name, +0x38 base type).
    static List<string> TypeChain(Proc p, ulong t)
    {
        List<string> r = new List<string>();
        for (int d = 0; d < 12 && p.InImage(t); d++)
        {
            ulong info = PQ(p, t);
            if (!p.InImage(info)) break;
            string n = PStr(p, PQ(p, info));
            if (n == null) break;
            r.Add(n);
            ulong sup = PQ(p, info + 0x38);
            if (sup == t) break;
            t = sup;
        }
        return r;
    }
    // 1 = the value at the start of the object belongs to WorldRenderSettings(Base) or a class derived from it,
    // -1 = it names a different type, 0 = not identifiable. The value is tried as type info itself and as a
    // vtable whose getType() function is a plain 'lea/mov rax,[rip+x]; ret'.
    int TypeOf(Proc p, ulong v, out string what)
    {
        List<ulong> types = new List<ulong>();
        types.Add(v);
        for (int i = 0; i < 12; i++)
        {
            ulong fn = PQ(p, v + (ulong)(i * 8));
            if (!p.InImage(fn)) break;
            for (int hop = 0; hop < 3; hop++)
            {
                byte[] c = p.Read(fn, 16);
                if (c == null) break;
                if (c[0] == 0xE9) { fn = (ulong)((long)fn + 5 + BitConverter.ToInt32(c, 1)); continue; }
                if (c[0] == 0x48 && (c[1] == 0x8D || c[1] == 0x8B) && c[2] == 0x05 && c[7] == 0xC3)
                {
                    ulong t = (ulong)((long)fn + 7 + BitConverter.ToInt32(c, 3));
                    if (c[1] == 0x8B) t = PQ(p, t);
                    if (!types.Contains(t)) types.Add(t);
                }
                break;
            }
        }
        string other = null;
        foreach (ulong t in types)
        {
            List<string> chain = TypeChain(p, t);
            if (chain.Count == 0) continue;
            bool wrs = false;
            foreach (string n in chain) if (n.StartsWith(WRS_NAME, StringComparison.Ordinal)) wrs = true;   // WorldRenderSettings(Base)
            if (wrs) { what = string.Join(" < ", chain.ToArray()); return 1; }
            if (other == null) other = string.Join(" < ", chain.ToArray());
        }
        what = other ?? "-";
        return other != null ? -1 : 0;
    }
    // Which object types may be written to. If at least one type is confirmed as WorldRenderSettings, only
    // confirmed types are used. Without engine field data an unconfirmed type is never used.
    Dictionary<ulong, bool> AcceptTypes(Proc p, WrsLayout L, List<ulong> vts, out bool confirmed)
    {
        Dictionary<ulong, bool> yes = new Dictionary<ulong, bool>(), rest = new Dictionary<ulong, bool>();
        confirmed = false;
        foreach (ulong v in vts)
        {
            string what;
            int r = TypeOf(p, v, out what);
            Log("Object type 0x" + (v - p.Base).ToString("X") + ": " + (r > 0 ? "confirmed" : r < 0 ? "other type" : "not identifiable") + " (" + what + ")");
            if (r > 0) yes[v] = true; else rest[v] = true;
        }
        if (yes.Count > 0) { confirmed = true; return yes; }
        if (!L.Strong)
        {
            Log("Safety: no object type could be confirmed and no field data is available - nothing will be written");
            return yes;
        }
        Log("No object type could be confirmed - relying on the field checks");
        return rest;
    }

    // ---------------- exact type of a single object (v1.4.3) ----------------
    // 1 = the type data at t describes WorldRenderSettings(Base) or a class derived from it, -1 = another type,
    // 0 = not readable as type data.
    int TypeAt(Proc p, ulong t)
    {
        int r;
        lock (typeCache) if (typeCache.TryGetValue(t, out r)) return r;
        if (!p.InImage(t)) return 0;
        List<string> chain = TypeChain(p, t);
        if (chain.Count == 0) return 0;
        r = -1;
        foreach (string n in chain) if (n == WRS_NAME || n == WRS_NAME + "Base") r = 1;
        bool isNew;
        lock (typeCache) { isNew = !typeCache.ContainsKey(t); typeCache[t] = r; }
        if (isNew && r > 0) Log("Type data 0x" + (t - p.Base).ToString("X") + ": " + string.Join(" < ", chain.ToArray()));
        return r;
    }
    // b = the object's first bytes (at least 0x14).
    int KindOf(Proc p, byte[] b)
    {
        if (!cfg.ExactTypes) return K_LEGACY;
        ulong t = U64(b, 8);
        if (t == 0) return K_COPY;
        int r = TypeAt(p, t);
        if (r > 0) return U32(b, 0x10) != 0 ? K_LIVE : K_RELEASED;
        return r < 0 ? K_OTHER : K_UNKNOWN;
    }

    bool Writable(int kind)
    {
        if (kind == K_LEGACY || kind == K_LIVE) return true;

        return false;
    }

    // Second look at new candidates: still the same type, still valid and practically unchanged.
    // Memory that is being freed or reused changes in the meantime; real settings objects do not.
    void Promote(Proc p, WrsLayout L)
    {
        long now = clock.ElapsedMilliseconds;
        List<KeyValuePair<ulong, Cand>> due = new List<KeyValuePair<ulong, Cand>>();
        lock (setLock) foreach (KeyValuePair<ulong, Cand> kv in pending) if (now - kv.Value.Seen >= (kv.Value.Late ? cfg.WaitLateMs : cfg.WaitNewMs)) due.Add(kv);
        if (due.Count == 0) return;
        int added = 0, rejected = 0, capped = 0, fullOk = 0, side = 0, skipped = 0;
        foreach (KeyValuePair<ulong, Cand> kv in due)
        {
            ulong o = kv.Key;
            Cand c = kv.Value;
            byte[] b = p.Read(o, L.Size);
            bool ok = b != null && U64(b, 0) == c.Vt && L.Check(b, 0, p);
            if (ok)
            {
                int same = 0, tot = 0;
                for (int i = 8; i + 4 <= L.Size; i += 4)
                {
                    if (i == L.OffUp || i == L.OffFs || i == L.OffFg) continue;
                    tot++;
                    if (U32(b, i) == U32(c.Snap, i)) same++;
                }
                ok = same * 100 >= tot * 95;
            }
            if (ok && !L.Strong && PointerLike(p, b, L)) ok = false;
            int kind = ok ? KindOf(p, b) : K_LEGACY;
            bool main = ok && IsMainView(b);
            lock (setLock)
            {
                // a registered object confirms its type: later searches look for this type directly
                if (kind == K_LIVE) { exactSeen = true; if (!vtables.ContainsKey(c.Vt)) vtables[c.Vt] = true; }
            }
            bool writable = ok && Writable(kind);
            if (ok) LogObject(o, c.Vt, b, L, kind, !writable ? "  -> " + KindText[kind] + ", left alone" : main ? "" : "  -> other view, left alone");
            lock (setLock)
            {
                pending.Remove(o);
                if (!ok)
                {
                    int k;
                    strikes.TryGetValue(o, out k);
                    strikes[o] = k + 1;
                    rejected++;
                    continue;
                }
                if (kind >= 0) kindCount[kind]++;
                // not written to, but watched: the address is searched again when the object changes (see CheckSideViews)
                if (!writable) { strikes[o] = 99; sideViews[o] = c.Vt; skipped++; continue; }
                if (!main) { strikes[o] = 99; sideViews[o] = c.Vt; side++; sideCount++; continue; }
                if (targets.Count >= MAX_TARGETS) { capped++; continue; }
                targets[o] = c.Vt;
                added++;
            }
            if (L.Full != null)
            {
                byte[] f = p.Read(o, L.Full.Size);
                if (f != null && L.Full.Check(f, 0, p)) fullOk++;
            }
        }
        int total;
        lock (setLock) total = targets.Count;
        if (side > 0) Log("Settings objects: " + side + " of another view (reflection, preview, ...) left alone");
        if (skipped > 0) Log("Settings objects: " + skipped + " not referenced or not identified as settings - left alone");
        if (added > 0 || rejected > 0 || capped > 0)
            Log("Settings objects: " + added + " accepted" +
                (L.Full != null && added > 0 ? " (" + fullOk + " of them also match the full 0x" + L.Full.Size.ToString("X") + " layout)" : "") +
                ", " + rejected + " rejected at the second look" + (capped > 0 ? ", " + capped + " over the limit of " + MAX_TARGETS : "") +
                " - " + total + " in use");
    }
    // Settings of the main game view have the final post-processing, the sky and distortion switched on. Other views
    // (reflections, previews, offscreen renders) have some of them off; they are left alone, because switching them to
    // DLSS / FSR 3 can crash the game while it builds a new scene.
    bool IsMainView(byte[] b)
    {
        foreach (int off in viewOffs) if (off < 0 || off >= b.Length || b[off] != 1) return false;
        return true;
    }
    void LogObject(ulong o, ulong vt, byte[] b, WrsLayout L, int kind, string note)
    {
        if (!cfg.LogObjects || objectLines >= LOG_OBJECTS_MAX) return;
        objectLines++;
        StringBuilder sb = new StringBuilder();
        sb.Append("Object 0x" + o.ToString("X") + " type 0x" + (vt - procBase).ToString("X") + " at " + (sessionClock.ElapsedMilliseconds / 1000) + " s: Up=0x" + U32(b, L.OffUp).ToString("X") + " FS=" + U32(b, L.OffFs));
        foreach (string n in LogViewFields)
        {
            int off;
            if (L.BoolByName.TryGetValue(n, out off) && off < b.Length) sb.Append(" " + n.Replace("Enable", "") + "=" + b[off]);
        }
        if (kind >= 0) sb.Append(" Kind=" + (kind == K_UNKNOWN ? "unknown" : kind == K_LIVE ? "registered" : kind == K_COPY ? "copy" : kind == K_RELEASED ? "unreferenced" : "other") +
            " Refs=" + U32(b, 0x10));
        sb.Append(note);
        if (objectLines == LOG_OBJECTS_MAX) sb.Append("  (no more object lines in this session)");
        Log(sb.ToString());
    }
    // Other views are checked once a second. When one is freed or replaced, its memory may later hold new settings,
    // so the address is searched again. If it turns into a main view, it is searched again as well.
    // The same list holds main view objects that are not written to (released by the game, not identified).
    void CheckSideViews(Proc p, WrsLayout L)
    {
        List<KeyValuePair<ulong, ulong>> list;
        lock (setLock) list = new List<KeyValuePair<ulong, ulong>>(sideViews);
        foreach (KeyValuePair<ulong, ulong> kv in list)
        {
            byte[] b = p.Read(kv.Key, L.Size);
            bool valid = b != null && U64(b, 0) == kv.Value && L.Check(b, 0, p);
            if (valid && (!IsMainView(b) || !Writable(KindOf(p, b)))) continue;
            lock (setLock) { sideViews.Remove(kv.Key); strikes.Remove(kv.Key); }
        }
    }
    // Only used without engine field data: refuse an object if a field we would write to is part of
    // something that looks like a pointer to committed memory.
    static bool PointerLike(Proc p, byte[] b, WrsLayout L)
    {
        int[] offs = { L.OffUp, L.OffFs, L.OffFg };
        foreach (int off in offs)
        {
            int a = off & ~7;
            if (a + 8 > b.Length) continue;
            ulong q = BitConverter.ToUInt64(b, a);
            if (q < 0x10000 || q >= 0x800000000000UL) continue;
            Proc.MBI m;
            if (p.Query(q, out m) && m.State == 0x1000) return true;
        }
        return false;
    }

    void Enforce(Proc p, WrsLayout L)
    {
        List<KeyValuePair<ulong, ulong>> list = new List<KeyValuePair<ulong, ulong>>();
        lock (setLock) foreach (KeyValuePair<ulong, ulong> kv in targets) list.Add(kv);
        int md, family;
        lock (setLock) { md = mode; family = fam; }
        int requested = md;
        bool unavailable = md != 0 && (family == FAM_FSR || !nvidia) && !L.HasFsr;
        confirmed = waiting = failed = 0;
        bool useFsr = family == FAM_FSR || !nvidia;
        if (useFsr && !L.HasFsr) md = 0;    // FSR 3 not found in this game version: leave the game's own TAA
        uint upWant = md == 0 ? 0 : (useFsr ? L.UpFsr[md] : L.Up[md]);
        uint fsWant = md == 0 ? L.FsNone : L.FsTu;
        int dropped = 0, switched = 0, released = 0, resets = 0, restored = 0;
        long now = clock.ElapsedMilliseconds;
        if (fsWant != lastFsWant || upWant != lastUpWant)
        {
            // the user chose another mode: differences are no resets by the game
            lastFsWant = fsWant; lastUpWant = upWant;
            guards.Clear();
        }
        foreach (KeyValuePair<ulong, ulong> kv in list)
        {
            ulong o = kv.Key;
            // check the object again right before every write: if it was freed or replaced, leave it alone
            byte[] b = p.Read(o, L.Size);
            if (b == null || U64(b, 0) != kv.Value || !L.Check(b, 0, p)) { lock (setLock) targets.Remove(o); dropped++; continue; }
            int kind = KindOf(p, b);
            if (kind == K_LIVE && !exactSeen) { lock (setLock) { exactSeen = true; if (!vtables.ContainsKey(kv.Value)) vtables[kv.Value] = true; } }
            if (!Writable(kind))
            {
                // the game released the object (or it is not a settings object after all): nothing is written any more
                lock (setLock) { targets.Remove(o); strikes[o] = 99; sideViews[o] = kv.Value; }
                released++;
                continue;
            }
            if (!IsMainView(b))
            {

                lock (setLock) { targets.Remove(o); strikes[o] = 99; sideViews[o] = kv.Value; }
                switched++;
                continue;
            }
            ApplyGuard guard;
            if (!guards.TryGetValue(o, out guard)) guards[o] = guard = new ApplyGuard();
            bool fsDiff = U32(b, L.OffFs) != fsWant;
            bool upDiff = md != 0 && U32(b, L.OffUp) != upWant;
            bool fgDiff = U32(b, L.OffFg) != L.FgOff;
            bool reset = md != 0 && guard.Confirmed && (fsDiff || upDiff);
            if (reset && !guard.Pending) resets++;
            if (guard.Wait(reset, now, cfg.WaitAfterResetMs)) { waiting++; continue; }
            bool ok = true;
            if (fsDiff || upDiff || fgDiff)
            {
                // Stop on the first failure. Revalidate on the next pass before any retry.
                ok = (!fsDiff || p.Write32(o + (ulong)L.OffFs, fsWant))
                  && (!upDiff || p.Write32(o + (ulong)L.OffUp, upWant))
                  && (!fgDiff || p.Write32(o + (ulong)L.OffFg, L.FgOff));
                if (ok)
                {
                    byte[] after = p.Read(o, L.Size);
                    ok = after != null && L.Check(after, 0, p) && U64(after, 0) == kv.Value
                      && U64(after, 8) == U64(b, 8) && Writable(KindOf(p, after)) && IsMainView(after)
                      && U32(after, L.OffFs) == fsWant && (md == 0 || U32(after, L.OffUp) == upWant)
                      && U32(after, L.OffFg) == L.FgOff;
                }
            }
            guard.Finish(ok);
            if (ok) { confirmed++; if (reset) restored++; }
            else
            {
                failed++;
                if (++failures <= 10) Log("Update or readback failed. Rechecking on next pass.");
            }
        }
        lock (setLock)
        {
            if (guards.Count > targets.Count || dropped + switched + released > 0)
                foreach (ulong o in new List<ulong>(guards.Keys)) if (!targets.ContainsKey(o)) guards.Remove(o);
            result = unavailable ? "FSR 3 unavailable" : failed > 0 ? "settings update incomplete" :
                waiting > 0 ? "waiting after reset" : confirmed == 0 ? "checking settings" :
                md == 0 ? "upscaling off" : "settings verified";
            if (mode == requested && fam == family && targets.Count > 0) state = result;
        }

        if (resets > 0)
        {
            sceneObjects += resets;
            if (now - lastResetLog > 1000) sceneEvents++;
            lastResetLog = now;
        }
        if ((resets > 0 || (restored > 0 && cfg.WaitAfterResetMs > 0)) && sceneLines < LOG_SCENE_MAX)
        {
            sceneLines++;
            string s;
            if (resets > 0)
                s = "Scene change: the game reset the upscaler in " + resets + " of " + list.Count + " settings objects - " +
                    (cfg.WaitAfterResetMs > 0 ? "waiting " + cfg.WaitAfterResetMs + " ms before setting it again" : "verified restores: " + restored);
            else s = "Scene change: upscaler set again in " + restored + " settings objects after the wait";
            if (sceneLines == LOG_SCENE_MAX) s += "  (no more scene change lines in this session)";
            Log(s);
        }
        if (dropped > 0 || switched > 0 || released > 0)
        {
            int n;
            lock (setLock) n = targets.Count;
            if (switched > 0) Log("Settings objects: " + switched + " now belong to another view - left alone");
            if (released > 0) Log("Settings objects: " + released + " no longer referenced - left alone - " + n + " in use");
            if (dropped > 0) Log("Settings objects: " + dropped + " no longer valid and dropped - " + n + " in use");
        }
    }
    void LogSummary(long seconds)
    {
        int n;
        lock (setLock) n = targets.Count;
        Log("Summary after " + seconds + " s: verified last pass " + confirmed + ", waiting " + waiting + ", failed attempts this session " + failures + " / " +
            (cfg.ExactTypes ? "settings objects seen: registered " + kindCount[K_LIVE] + ", copy " + kindCount[K_COPY] + ", unreferenced " + kindCount[K_RELEASED] +
                ", other type " + kindCount[K_OTHER] + ", not identifiable " + kindCount[K_UNKNOWN] + "; " : "") +
            "other views: " + sideCount + "; in use now: " + n + "; scene changes with a reset by the game: " + sceneEvents + " (" + sceneObjects + " objects)");
    }

    void Worker()
    {
        Dictionary<int, bool> done = new Dictionary<int, bool>();
        while (!closing)
        {
            int pid = -1;
            try
            {
                foreach (Process x in Process.GetProcessesByName("FC27"))
                {
                    if (pid < 0 && !done.ContainsKey(x.Id)) pid = x.Id;
                    x.Dispose();
                }
            }
            catch { }
            if (pid < 0) { state = "waiting for FC 27"; Thread.Sleep(500); continue; }
            done[pid] = true;
            try { Session(pid); }
            catch (Exception ex) { Log("ERROR: " + ex); }
            lock (setLock) { targets.Clear(); regions.Clear(); vtables.Clear(); }
            state = "waiting for FC 27";
        }
    }

    void Session(int pid)
    {
        Proc p = Proc.Open(pid);
        if (p.H == IntPtr.Zero)
        {
            Log("No access to FC27.exe (PID " + pid + ", error " + p.LastError + ")");
            Thread.Sleep(3000);
            bool alive = false;
            try { using (Process x = Process.GetProcessById(pid)) alive = !x.HasExited; } catch (ArgumentException) { alive = false; } catch { alive = true; }
            if (alive)
            {
                state = "no access to FC 27";
                Osd("No access to FC 27.\nThe game must be started through the FC Live Editor\nand the switch needs administrator rights.", 9000, true);
            }
            return;
        }
        try { Run(p); }
        finally { gamePid=0; p.Close(); }
    }

    void Run(Proc p)
    {
        Stopwatch life = Stopwatch.StartNew();
        ulong imgBase = 0x140000000UL;
        byte[] hdr = null;
        while (!closing && p.Alive() && life.ElapsedMilliseconds < 30000)
        {
            try { using (Process x = Process.GetProcessById(p.Pid)) imgBase = (ulong)(long)x.MainModule.BaseAddress; } catch { }
            hdr = p.Read(imgBase, 0x1000);
            if (hdr != null && hdr[0] == 'M' && hdr[1] == 'Z') break;
            hdr = null;
            Thread.Sleep(50);
        }
        if (hdr == null) return;
        int pe = BitConverter.ToInt32(hdr, 0x3C);
        if (pe <= 0 || pe > 0xE00 || U32(hdr, pe) != 0x4550) { Log("PE header unreadable"); return; }
        uint stamp = U32(hdr, pe + 8);
        p.Base = imgBase;
        procBase = imgBase;
        p.ImgSize = U32(hdr, pe + 24 + 56);

        // The launcher starts FC27.exe once briefly and then restarts it - skip that short-lived instance.
        while (!closing && p.Alive() && life.ElapsedMilliseconds < 2500) Thread.Sleep(100);
        if (!p.Alive()) { Log("FC27.exe PID " + p.Pid + " was only the short launcher process"); return; }
        Log("FC27.exe PID " + p.Pid + " detected, version 0x" + stamp.ToString("X8") + ", base 0x" + imgBase.ToString("X"));

        state = "reading game data ...";
        WrsLayout L = null;
        int attempts = stamp == BUILTIN_STAMP ? 6 : 24;
        for (int attempt = 0; attempt < attempts && L == null && !closing && p.Alive(); attempt++)
        {
            try { L = new Resolver(p, Log).Resolve(); }
            catch (Exception ex) { Log("Engine analysis: " + ex.Message); }
            if (L == null)
            {
                state = "reading game data ... (attempt " + (attempt + 2) + ")";
                for (int t = 0; t < 50 && !closing && p.Alive(); t++) Thread.Sleep(100);
            }
        }
        if (L == null && stamp == BUILTIN_STAMP && p.Alive() && !closing)
        {
            Log("Engine analysis failed - using the built-in values with extra safety checks");
            L = WrsLayout.Builtin(imgBase);
        }
        if (L == null)
        {
            if (!p.Alive() || closing) return;
            state = "this FC 27 version is not supported";
            Log("Graphics settings not found in this game version - switch inactive.");
            Osd("DLSS Switch: The graphics settings were not found\nin this FC 27 version. Switch inactive.", 9000, true);
            while (!closing && p.Alive()) Thread.Sleep(1000);
            return;
        }
        if (stamp == BUILTIN_STAMP && L.Strong)
        {
            WrsLayout B = WrsLayout.Builtin(imgBase);
            bool same = B.OffUp == L.OffUp && B.OffFs == L.OffFs && B.OffFg == L.OffFg && B.OffN == L.OffN && B.OffCs == L.OffCs;
            for (int i = 1; i <= 5; i++) if (B.Up[i] != L.Up[i] || B.UpFsr[i] != L.UpFsr[i]) same = false;
            if (B.HasFsr != L.HasFsr) same = false;
            if (B.FsNone != L.FsNone || B.FsTu != L.FsTu || B.FgOff != L.FgOff) same = false;
            if (!same)
            {
                Log("MISMATCH in engine analysis: Up=0x" + L.OffUp.ToString("X") + " FS=0x" + L.OffFs.ToString("X") + " FG=0x" + L.OffFg.ToString("X") +
                    " N=0x" + L.OffN.ToString("X") + " CS=0x" + L.OffCs.ToString("X") + " - using the built-in values with extra safety checks");
                L = B;
            }
            else if (L.Size > B.Size)
            {
                // The engine describes the whole object; the switch reads and checks the first 0x2E8 bytes,
                // which is the part that is known to work. The full layout is still tested for the log.
                Log("Engine analysis matches the known values (full object 0x" + L.Size.ToString("X") + " bytes: " + L.Counts() + ")");
                L = L.Window(B.Size);
            }
            else Log("Engine analysis matches the known values.");
        }
        else if (L.Strong && L.Size > CHECK_WINDOW && L.Full == null)
        {
            // Other game versions: the engine describes the whole object (0x910 bytes in FC 27). Live objects can hold
            // values in the back part that do not fit the field types, so a check over the whole object rejects real
            // settings (the switch then has no visible effect). As with the known version, the checks use the first
            // 0x2E8 bytes, which hold every field the switch reads or writes.
            int[] need = { L.OffUp, L.OffFs, L.OffFg, L.OffN, L.OffCs };
            bool fits = true;
            foreach (int o in need) if (o + 4 > CHECK_WINDOW) fits = false;
            foreach (string n in MainViewFields) { int off; if (L.BoolByName.TryGetValue(n, out off) && off >= CHECK_WINDOW) fits = false; }
            if (fits)
            {
                Log("Engine analysis: full object 0x" + L.Size.ToString("X") + " bytes (" + L.Counts() + ") - the checks use the first 0x" + CHECK_WINDOW.ToString("X") + " bytes");
                L = L.Window(CHECK_WINDOW);
            }
        }
        Log("Layout: " + L.Source + "  Up=0x" + L.OffUp.ToString("X") + " FS=0x" + L.OffFs.ToString("X") + " FG=0x" + L.OffFg.ToString("X") +
            " N=0x" + L.OffN.ToString("X") + " CS=0x" + L.OffCs.ToString("X") + " size=0x" + L.Size.ToString("X") +
            "  DLSS values " + L.Up[1].ToString("X") + "/" + L.Up[2].ToString("X") + "/" + L.Up[3].ToString("X") + "/" + L.Up[4].ToString("X") + "/" + L.Up[5].ToString("X") +
            "  FSR3 values " + (L.HasFsr ? L.UpFsr[1].ToString("X") + "/" + L.UpFsr[2].ToString("X") + "/" + L.UpFsr[3].ToString("X") + "/" + L.UpFsr[4].ToString("X") + "/" + L.UpFsr[5].ToString("X") : "missing"));
        Log("Checks: " + (L.Strong ? "full field check (" + L.Counts() + ")" : "basic check only (no field data)"));
        sessionClock = life;
        objectLines = 0;
        viewOffs = new List<int>();
        if (cfg.MainViewOnly)
        {
            foreach (string n in MainViewFields)
            {
                int off;
                if (L.BoolByName.TryGetValue(n, out off) && off >= 0 && off < L.Size) viewOffs.Add(off);
            }
            if (viewOffs.Count == MainViewFields.Length) Log("Main view only: DLSS / FSR 3 is set only where " + string.Join(", ", MainViewFields) + " are on");
            else
            {
                state = "inactive (main view not identified)";
                Log(state);
                while (p.Alive() && !closing) Thread.Sleep(500);
                return;
            }
        }
        else Log("Main view only: off (MainViewOnly=0) - every view is changed");
        Log("Options: ExactTypes=" + (cfg.ExactTypes ? 1 : 0) + " WaitNewMs=" + cfg.WaitNewMs +
            " WaitLateMs=" + cfg.WaitLateMs + " WaitAfterResetMs=" + cfg.WaitAfterResetMs);
        gamePid = p.Pid;

        lock (typeCache) typeCache.Clear();
        exactSeen = false;
        kindCount = new int[5];
        sideCount = 0; sceneLines = 0; sceneEvents = 0; sceneObjects = 0; lastResetLog = -100000;
        guards.Clear(); failures = this.confirmed = waiting = failed = 0;
        lastFsWant = 0xFFFFFFFF; lastUpWant = 0xFFFFFFFF;
        long nextSummary = life.ElapsedMilliseconds + SUMMARY_EVERY_MS;

        List<ulong> vtRva = new List<ulong>();
        if (cfg.NoDefaults) Log("Test mode: without saved and built-in object types");
        else
        {
            LoadCache(stamp, vtRva);
            if (stamp == BUILTIN_STAMP)
                foreach (ulong v in BuiltinVtRva) if (!vtRva.Contains(v)) vtRva.Add(v);
        }
        Dictionary<ulong, bool> accepted = new Dictionary<ulong, bool>();
        List<ulong> vts = new List<ulong>();
        bool confirmed = false;
        if (vtRva.Count > 0)
        {
            foreach (ulong r in vtRva) vts.Add(imgBase + r);
            accepted = AcceptTypes(p, L, vts, out confirmed);
        }
        typesConfirmed = confirmed;
        relaxRequested = false;
        relaxVotes = 0;
        lock (setLock)
        {
            targets.Clear(); pending.Clear(); strikes.Clear(); regions.Clear(); vtables.Clear(); sideViews.Clear();
            foreach (ulong v in accepted.Keys) vtables[v] = true;
        }
        if (vtRva.Count > 0 && accepted.Count == 0)
        {
            state = "inactive (settings could not be identified safely)";
            Osd("DLSS Switch: the graphics settings could not be\nidentified safely in this FC 27 version. Switch inactive.", 9000, true);
            while (!closing && p.Alive()) Thread.Sleep(1000);
            Log("FC27.exe PID " + p.Pid + " exited after " + (life.ElapsedMilliseconds / 1000) + " s");
            return;
        }
        Log("Object types in use: " + accepted.Count + " of " + vtRva.Count);

        state = "searching graphics settings ...";
        Thread scan = null;
        bool scanIsFull = false;
        long nextFull = life.ElapsedMilliseconds + 1000;
        long lastRegion = life.ElapsedMilliseconds;
        int okScans = 0;
        bool announced = false, cached = false;
        // early in the game start the code may not be readable yet: try to confirm the types again later
        long recheckAt = confirmed || vts.Count == 0 ? long.MaxValue : life.ElapsedMilliseconds + 20000;
        int rechecks = 0;
        while (!closing && p.Alive())
        {
            if (life.ElapsedMilliseconds >= recheckAt)
            {
                recheckAt = ++rechecks < 3 ? life.ElapsedMilliseconds + 40000 : long.MaxValue;
                bool conf;
                Dictionary<ulong, bool> again = AcceptTypes(p, L, vts, out conf);
                if (conf)
                {
                    recheckAt = long.MaxValue;
                    lock (setLock)
                    {
                        vtables.Clear();
                        foreach (ulong v in again.Keys) vtables[v] = true;
                        List<ulong> drop = new List<ulong>();
                        foreach (KeyValuePair<ulong, ulong> kv in targets) if (!again.ContainsKey(kv.Value)) drop.Add(kv.Key);
                        foreach (ulong o in drop) targets.Remove(o);
                        drop.Clear();
                        foreach (KeyValuePair<ulong, Cand> kv in pending) if (!again.ContainsKey(kv.Value.Vt)) drop.Add(kv.Key);
                        foreach (ulong o in drop) pending.Remove(o);
                    }
                    Log("Object types confirmed now - using " + again.Count + " of " + vts.Count);
                    typesConfirmed = true;
                }
            }
            if (relaxRequested && (scan == null || !scan.IsAlive))
            {
                relaxRequested = false;
                L = L.Basic();
                Log("The field data does not fit the objects of the confirmed type - using basic checks for that type only");
                nextFull = 0;
            }

            bool scanning = scan != null && scan.IsAlive;
            if (!scanning)
            {
                if (scan != null && scanIsFull)
                {
                    // a full search just finished: plan the next one
                    int cnt;
                    lock (setLock) cnt = targets.Count + pending.Count;
                    if (cnt > 0) okScans++;
                    if (cnt == 0) nextFull = life.ElapsedMilliseconds + 10000;
                    else if (okScans == 1) nextFull = life.ElapsedMilliseconds + 45000;
                    else if (okScans == 2) nextFull = life.ElapsedMilliseconds + 120000;
                    else nextFull = long.MaxValue;
                    scanIsFull = false;
                }
                if (rescanRequested) { rescanRequested = false; nextFull = 0; }
                if (life.ElapsedMilliseconds >= nextFull)
                {
                    scanIsFull = true;
                    nextFull = long.MaxValue;
                    scan = new Thread(delegate () { ScanJob(p, L, true); });
                    scan.IsBackground = true;
                    scan.Priority = ThreadPriority.BelowNormal;
                    scan.Start();
                }
                else if (life.ElapsedMilliseconds - lastRegion > 15000)
                {
                    lastRegion = life.ElapsedMilliseconds;
                    int rc;
                    lock (setLock) rc = regions.Count;
                    if (rc > 0)
                    {
                        scan = new Thread(delegate () { ScanJob(p, L, false); });
                        scan.IsBackground = true;
                        scan.Priority = ThreadPriority.BelowNormal;
                        scan.Start();
                    }
                }
            }

            Promote(p, L);
            Enforce(p, L);
            if (clock.ElapsedMilliseconds >= nextSideCheck) { nextSideCheck = clock.ElapsedMilliseconds + 1000; CheckSideViews(p, L); }
            int n;
            lock (setLock) n = targets.Count;
            if (n > 0 && !cached) { cached = true; SaveCache(stamp, imgBase); }
            bool busy = scan != null && scan.IsAlive && scanIsFull;

            if (n == 0) state = busy ? "searching graphics settings ..." : "waiting for the graphics settings ...";
            if (n > 0 && !announced && life.ElapsedMilliseconds > 6000) { announced = true; ShowStatus(true); }
            if (life.ElapsedMilliseconds >= nextSummary) { nextSummary = life.ElapsedMilliseconds + SUMMARY_EVERY_MS; LogSummary(life.ElapsedMilliseconds / 1000); }
            Thread.Sleep(200);
        }
        if (scan != null) scan.Join(3000);
        gamePid = 0;
        LogSummary(life.ElapsedMilliseconds / 1000);
        Log("FC27.exe PID " + p.Pid + " exited after " + (life.ElapsedMilliseconds / 1000) + " s");

    }
}

internal sealed class ApplyGuard
{
    private bool started;
    public bool Pending { get { return started; } }
    private long start;
    public bool Confirmed { get; private set; }
    public bool Wait(bool mismatch, long now, int delay)
    {
        if (!Confirmed || !mismatch)
        {
            started = false;
            return false;
        }
        if (!started)
        {
            started = true;
            start = now;
        }
        return now - start < delay;
    }
    public void Finish(bool ok)
    {
        Confirmed = ok;
        started = false;
    }
}

internal sealed class PadKeys
{
    long t0, next;
    bool held, fired, wait, prevOpen, pa, pb;
    int last = -1;
    public void Reset()
    {
        held = fired = wait = prevOpen = pa = pb = false;
        last = -1; next = 0;
    }
    static int Dir(int b, int x, int y)
    {
        if ((b & 1) != 0) return 0;
        if ((b & 2) != 0) return 1;
        if ((b & 4) != 0) return 2;
        if ((b & 8) != 0) return 3;
        long ax = x < 0 ? -(long)x : x, ay = y < 0 ? -(long)y : y;
        if (ax <= 7849 && ay <= 7849) return -1;
        return ax >= ay ? (x > 0 ? 3 : 2) : (y > 0 ? 0 : 1);
    }
    public int Step(long ms, bool chord, int b, int x, int y, bool open)
    {
        if (!chord) { held = false; fired = false; }
        else
        {
            if (!held) { held = true; fired = false; t0 = ms; }
            if (!fired && ms - t0 >= 800) { fired = true; return 6; }
        }
        if (open && !prevOpen) wait = true;
        prevOpen = open;
        bool a = (b & 0x1000) != 0, c = (b & 0x2000) != 0;
        int d = Dir(b, x, y), r = -1;
        if (chord || !open || wait)
        {
            if (wait && !chord && open && d < 0 && !a && !c) wait = false;
            pa = a; pb = c; last = -1;
            return -1;
        }
        if (d < 0) last = -1;
        else if (d != last) { last = d; next = ms + 400; r = d; }
        else if (ms >= next) { next = ms + 150; r = d; }
        if (a && !pa) r = 4; else if (c && !pb) r = 5;
        pa = a; pb = c;
        return r;
    }
}

internal sealed class PadGate
{
    long start;
    bool counting, lastClose;
    public bool Ready { get; private set; }
    public void Reset()
    {
        Ready = false; counting = false; lastClose = false; start = 0;
    }
    public bool Step(long ms, bool focused, bool neutral, bool close)
    {
        if (!focused || close != lastClose)
        {
            Ready = false; counting = false;
            lastClose = close;
            if (!focused) return false;
        }
        if (Ready)
        {
            if (close && !neutral) { Ready = false; counting = false; }
            return Ready;
        }
        if (neutral)
        {
            if (!counting) { counting = true; start = ms; }
            if (ms - start >= 150) Ready = true;
        }
        else counting = false;
        return Ready;
    }
}

internal sealed class FocusRetry
{
    long start;
    bool active, did1, did2;
    public void Start(long ms, bool fromPad)
    {
        active = fromPad; start = ms; did1 = false; did2 = false;
    }
    public int Step(long ms, bool sameGameForeground, bool menuFocused, bool ready)
    {
        if (!active) return 0;
        if (!sameGameForeground || menuFocused) { active = false; return 0; }
        long e = ms - start;
        if (e >= 1800) { active = false; return 3; }
        if (!did1 && e >= 100) { did1 = true; return 1; }
        if (did1 && !did2 && e >= 300 && ready) { did2 = true; return 2; }
        return 0;
    }
}

// First-run setup. No downloads, shell commands or replacements.
internal static class FirstRun
{
    static readonly string[] files = new string[] {
        "nvngx_dlss.dll D00B5B0AB29C3CA101B70C3A5ECB3A01B7EF33766A3383A28A18623083E6123E",
        "nvngx_dlssg.dll 8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7",
        "sl.common.dll 38EEA3B4209AFC455636EA372B5933D65FCC13BECEC6C84D101DCFC4D8648F75",
        "sl.dlss.dll 18871EEA87C90345DA97D8109FAA81EA7D5840E8D99B51B55B0E46CFA177F84E",
        "sl.dlss_g.dll 3ED9538DF724993BEA8A050195A6A78B9C8C8A566D5B05ADE477AAB3C390E90F",
        "sl.interposer.dll B1D7395AEBD7B9722841D64DCF7433680020B6A8E421F851C16D5BA0C2182EDF",
        "sl.pcl.dll 5698C38E722318681F215C9FE68E45B9BEDD51378ACC699D8EEE26E961E57770",
        "sl.reflex.dll 443577E869352436FF7EC8F4D9C90418D3E95368436CE219261E0F4F07A38122"
    };
    static string Digest(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var hash = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
    }
    internal static string FindGame(string dir)
    {
        var folder = new DirectoryInfo(dir);
        for (int i=0; i<4 && folder!=null; ++i,folder=folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName,"FC27.exe"))) return folder.FullName;
        throw new IOException("Extract the entire FC27_DLSS_Switch folder into your EA SPORTS FC 27 folder, next to FC27.exe, then run the switch again.");
    }
    internal static int Prepare(string dir, bool needsNvidia, bool running)
    {
        if (!needsNvidia) return 0;
        string game = FindGame(dir);
        var add = new List<string>();
        var conflicts = new List<string>();
        foreach (var spec in files)
        {
            string name=spec.Split(' ')[0], dst=Path.Combine(game,name);
            if (File.Exists(dst))
            {
                if (Digest(dst)!=spec.Split(' ')[1]) conflicts.Add(name);
            }
            else add.Add(spec);
        }
        if (conflicts.Count!=0)
            throw new IOException("Different NVIDIA files are already installed. No files were replaced. Check your existing installation before using this package.\n\n"+string.Join(", ",conflicts.ToArray())+"\n\nFor FSR 3 only, set GPU=Other in FC27_DLSS_Switch.ini.");
        if(add.Count==0)return 0;
        if(running)throw new IOException("Close FC 27 before the first NVIDIA setup, then run the switch again.");
        var staged = new List<string>();
        var installed = new List<string>();
        string receipt=Path.Combine(dir,"NVIDIA-files-added.txt");
        try
        {
            foreach(var spec in add)
            {
                string name=spec.Split(' ')[0], src=Path.Combine(dir,"files",name);
                string temp=Path.Combine(game,"FC27-Setup-"+Guid.NewGuid().ToString("N")+".tmp");
                File.Copy(src,temp,false);
                staged.Add(temp);
                if(Digest(temp)!=spec.Split(' ')[1])throw new IOException("Checksum failed for "+name+". Extract a fresh copy of the complete release.");
            }
            using(var log=new FileStream(receipt,FileMode.Append,FileAccess.Write,FileShare.Read))
            {
                for(int i=0;i<add.Count;i++)
                {
                    string dst=Path.Combine(game,add[i].Split(' ')[0]);
                    File.Move(staged[i],dst);
                    installed.Add(dst);
                }
                byte[] lines=Encoding.ASCII.GetBytes(string.Join("\r\n",add.ToArray())+"\r\n");
                log.Write(lines,0,lines.Length);
                log.Flush(true);
            }
            return installed.Count;
        }
        catch
        {
            for(int i=0;i<installed.Count;i++)
                try { if(Digest(installed[i])==add[i].Split(' ')[1])File.Delete(installed[i]); } catch {}
            throw;
        }
        finally
        {
            foreach(string path in staged)try { if(File.Exists(path))File.Delete(path); } catch {}
        }
    }
}
