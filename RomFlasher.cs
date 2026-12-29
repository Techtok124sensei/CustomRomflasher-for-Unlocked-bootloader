using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using ICSharpCode.SharpZipLib.BZip2;

static class Program {
    // Edit this text with your own details, then rebuild.
    const string DevInfo = "ROM Flasher\nDeveloper: Astro\nMade with help from Claude";

    [STAThread] static void Main() {
        Application.EnableVisualStyles();
        Application.Run(Menu());
    }

    static Form Window(string title, int w, int h) {
        return new Form { Text = title, ClientSize = new Size(w, h), StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedSingle, MaximizeBox = false };
    }
    static T Add<T>(Form f, T c, int x, int y, int w, int h) where T : Control {
        c.SetBounds(x, y, w, h); f.Controls.Add(c); return c;
    }

    static Form Menu() {
        var f = Window("ROM Flasher", 520, 420);
        Add(f, new Label { Text = "Welcome! '" + Environment.UserName + "' welcome to the menu pick these!" }, 15, 12, 490, 22);
        var fb = Add(f, new Button { Text = "Fastboot" }, 15, 45, 240, 45);
        var sl = Add(f, new Button { Text = "ADB Sideload" }, 265, 45, 240, 45);
        var log = Add(f, new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical }, 15, 100, 490, 270);
        var dev = Add(f, new Button { Text = "Learn more about the dev" }, 15, 380, 200, 30);
        dev.Click += (s, e) => MessageBox.Show(DevInfo, "About the developer");
        bool busy = false;
        Action<string> say = m => f.BeginInvoke((Action)(() => log.AppendText(m + Environment.NewLine)));
        Action<bool> start = fastboot => {
            var d = new OpenFileDialog { Filter = "ROM zip (*.zip)|*.zip" };
            if (d.ShowDialog() != DialogResult.OK) return;
            busy = true; fb.Enabled = sl.Enabled = false;
            new Thread(() => {
                try { if (fastboot) Fastboot(d.FileName, say, f); else Sideload(d.FileName, say); }
                catch (Exception ex) { say("STOPPED: " + ex.Message); }
                f.BeginInvoke((Action)(() => { busy = false; fb.Enabled = sl.Enabled = true; }));
            }) { IsBackground = true }.Start();
        };
        fb.Click += (s, e) => start(true);
        sl.Click += (s, e) => start(false);
        f.FormClosing += (s, e) => { if (busy) { e.Cancel = true; MessageBox.Show("Please wait until the current job finishes."); } };
        return f;
    }

    static string Run(string tool, string args, Action<string> say) {
        string exe = Path.Combine(Application.StartupPath, "platform-tools", tool + ".exe");
        if (!File.Exists(exe)) throw new Exception("Put Google's platform-tools folder next to RomFlasher.exe.");
        var output = new System.Text.StringBuilder();
        var p = new Process { StartInfo = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true } };
        DataReceivedEventHandler h = (s, e) => { if (e.Data != null) { lock (output) output.AppendLine(e.Data); say(e.Data); } };
        p.OutputDataReceived += h; p.ErrorDataReceived += h;
        p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine(); p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception(tool + " " + args + " failed.");
        return output.ToString();
    }

    static void Sideload(string zip, Action<string> say) {
        say("On the phone, open recovery and choose 'Apply update from ADB'.");
        Run("adb", "sideload \"" + zip + "\"", say);
        say("Sideload finished. Check the result on the phone screen.");
    }

    static void Fastboot(string zip, Action<string> say, Form f) {
        string dir = Path.Combine(Path.GetTempPath(), "RomFlasher_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            string payload = Path.Combine(dir, "payload.bin");
            say("Extracting payload.bin...");
            using (var z = ZipFile.OpenRead(zip)) {
                var entry = z.GetEntry("payload.bin");
                if (entry == null) throw new Exception("This zip has no payload.bin.");
                entry.ExtractToFile(payload);
            }
            var names = Payload.Extract(payload, dir, say);
            Run("fastboot", "getvar product", say);
            bool ok = (bool)f.Invoke((Func<bool>)(() => MessageBox.Show(f,
                "Flash " + names.Count + " images?\n\n" + string.Join(", ", names) +
                "\n\nThe ROM must be made for this exact model and the bootloader must be unlocked. A wrong ROM can brick the phone. Back up your data first.",
                "Confirm flashing", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes));
            if (!ok) { say("Cancelled. Nothing was flashed."); return; }
            Run("fastboot", "reboot fastboot", say);
            foreach (var n in names) Run("fastboot", "flash " + n + " \"" + Path.Combine(dir, n + ".img") + "\"", say);
            say("All images flashed. Check the ROM's instructions about wiping data before rebooting.");
        } finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

// Minimal reader for full (not incremental) Android OTA payload.bin files.
public static class Payload {
    [DllImport("liblzma.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int lzma_stream_buffer_decode(ref ulong memlimit, uint flags, IntPtr alloc,
        byte[] input, ref UIntPtr inPos, UIntPtr inSize, byte[] output, ref UIntPtr outPos, UIntPtr outSize);

    class Field { public int Id; public ulong Num; public byte[] Data; }
    static ulong Varint(byte[] b, ref int i) {
        ulong v = 0; int s = 0; byte c;
        do { c = b[i++]; v |= (ulong)(c & 127) << s; s += 7; } while (c >= 128);
        return v;
    }
    static List<Field> Parse(byte[] b) {
        var list = new List<Field>(); int i = 0;
        while (i < b.Length) {
            ulong key = Varint(b, ref i); var x = new Field { Id = (int)(key >> 3) };
            int type = (int)(key & 7);
            if (type == 0) x.Num = Varint(b, ref i);
            else if (type == 2) { x.Data = new byte[(int)Varint(b, ref i)]; Array.Copy(b, i, x.Data, 0, x.Data.Length); i += x.Data.Length; }
            else if (type == 1) i += 8; else if (type == 5) i += 4; else throw new Exception("Bad manifest.");
            list.Add(x);
        }
        return list;
    }
    static ulong Num(List<Field> l, int id) { var x = l.FirstOrDefault(y => y.Id == id); return x == null ? 0 : x.Num; }
    static byte[] Data(List<Field> l, int id) { var x = l.FirstOrDefault(y => y.Id == id); return x == null ? null : x.Data; }
    static ulong Big(BinaryReader r, int n) { ulong v = 0; foreach (var c in r.ReadBytes(n)) v = v << 8 | c; return v; }

    public static List<string> Extract(string path, string dir, Action<string> say) {
        var names = new List<string>();
        using (var r = new BinaryReader(File.OpenRead(path))) {
            if (new string(r.ReadChars(4)) != "CrAU" || Big(r, 8) != 2) throw new Exception("Unsupported payload.bin.");
            int size = checked((int)Big(r, 8)); uint sig = (uint)Big(r, 4);
            var m = Parse(r.ReadBytes(size));
            long baseOffset = 24L + size + sig;
            ulong block = Num(m, 3); if (block == 0) block = 4096;
            foreach (var part in m.Where(x => x.Id == 13).Select(x => Parse(x.Data))) {
                string name = System.Text.Encoding.UTF8.GetString(Data(part, 1));
                if (!Regex.IsMatch(name, "^[A-Za-z0-9_-]+$")) throw new Exception("Bad partition name.");
                long total = (long)Num(Parse(Data(part, 7)), 1);
                say("Unpacking " + name + " (" + total / 1048576 + " MB)");
                using (var img = File.Create(Path.Combine(dir, name + ".img"))) {
                    img.SetLength(total);
                    foreach (var op in part.Where(x => x.Id == 8).Select(x => Parse(x.Data))) {
                        int type = (int)Num(op, 1);
                        var ext = op.Where(x => x.Id == 6).Select(x => Parse(x.Data)).ToList();
                        if (type == 6 || type == 7) continue; // zero blocks: the new file is already zero-filled
                        if (type != 0 && type != 1 && type != 8)
                            throw new Exception("Operation type " + type + " not supported (incremental or zstd payload). Use ADB Sideload.");
                        r.BaseStream.Position = baseOffset + (long)Num(op, 2);
                        byte[] data = r.ReadBytes(checked((int)Num(op, 3)));
                        var hash = Data(op, 8);
                        if (hash != null) using (var sha = SHA256.Create())
                            if (!sha.ComputeHash(data).SequenceEqual(hash)) throw new Exception("payload.bin is corrupted.");
                        int outLen = checked((int)ext.Sum(e => (long)(Num(e, 2) * block)));
                        byte[] plain = data;
                        if (type == 1) using (var o = new MemoryStream()) using (var b = new BZip2InputStream(new MemoryStream(data))) { b.CopyTo(o); plain = o.ToArray(); }
                        if (type == 8) {
                            plain = new byte[outLen];
                            ulong limit = ulong.MaxValue; UIntPtr ip = UIntPtr.Zero, op2 = UIntPtr.Zero;
                            if (lzma_stream_buffer_decode(ref limit, 0, IntPtr.Zero, data, ref ip, (UIntPtr)data.Length, plain, ref op2, (UIntPtr)outLen) != 0)
                                throw new Exception("XZ decompression failed.");
                        }
                        int pos = 0;
                        foreach (var e in ext) {
                            int len = (int)Math.Min((long)(Num(e, 2) * block), plain.Length - pos);
                            img.Position = (long)(Num(e, 1) * block);
                            img.Write(plain, pos, len); pos += len;
                        }
                    }
                }
                names.Add(name);
            }
        }
        return names;
    }
}
