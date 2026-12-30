// KenshiTrainer.exe — Win7 风格控制面板（.NET Framework 4.x WinForms，C# 5）
// 通过命名管道控制 Meitou 代码 mod（KenshiTrainer.dll），并负责安装/启用该 mod。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KenshiTrainerUi
{
    internal static class Dbg
    {
        public static readonly bool On = Environment.GetEnvironmentVariable("KENSHI_TRAINER_DEBUG") == "1";
        public static void Log(string s)
        {
            if (!On) return;
            try
            {
                string p = Path.Combine(Path.GetTempPath(), "KenshiTrainer_debug.log");
                File.AppendAllText(p, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n");
            }
            catch { }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    internal sealed class GameState
    {
        public bool Connected;
        public bool God;
        public bool Carry;
        public bool Stack;
        public int Train;
        public long Money;
        public int Chars;
        public string Research = "";
        public string Player = "";
        public string Event = "";
    }

    internal sealed class PendingCommand
    {
        public string Command;
        public Action<string> Callback;
    }

    // ------------------------------------------------------------------ pipe

    internal sealed class TrainerPipe
    {
        public const string PipeName = "MeitouKenshiTrainer_v1";

        private readonly ConcurrentQueue<PendingCommand> _outbox = new ConcurrentQueue<PendingCommand>();
        private Thread _thread;
        private volatile bool _stop;
        private NamedPipeClientStream _pipe;
        private StreamReader _reader;
        private StreamWriter _writer;
        private int _lastStateTick;

        public event Action<bool> ConnectionChanged;
        public event Action<GameState> StateReceived;
        public event Action<string> Info;

        public void Start()
        {
            _thread = new Thread(Worker);
            _thread.IsBackground = true;
            _thread.Name = "KenshiTrainerPipe";
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            try { if (_pipe != null) _pipe.Dispose(); } catch { }
        }

        public bool IsConnected { get { return _pipe != null; } }

        public void Send(string command, Action<string> callback)
        {
            PendingCommand pc = new PendingCommand();
            pc.Command = command;
            pc.Callback = callback;
            _outbox.Enqueue(pc);
        }

        private void Worker()
        {
            while (!_stop)
            {
                if (_pipe == null)
                {
                    if (!TryConnect())
                    {
                        Thread.Sleep(500);
                        continue;
                    }
                }
                try
                {
                    PendingCommand pc;
                    while (_outbox.TryDequeue(out pc))
                    {
                        _writer.WriteLine(pc.Command);
                        string resp = _reader.ReadLine();
                        if (resp == null) throw new IOException("pipe closed");
                        Reply(pc, resp);
                    }
                    int now = Environment.TickCount;
                    if (unchecked(now - _lastStateTick) >= 350)
                    {
                        _lastStateTick = now;
                        _writer.WriteLine("STATE");
                        string resp = _reader.ReadLine();
                        if (resp == null) throw new IOException("pipe closed");
                        HandleState(resp);
                    }
                    Thread.Sleep(30);
                }
                catch (Exception)
                {
                    Disconnect();
                }
            }
        }

        private bool TryConnect()
        {
            try
            {
                NamedPipeClientStream p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                p.Connect(250);
                _reader = new StreamReader(p, new UTF8Encoding(false), false, 4096, true);
                _writer = new StreamWriter(p, new UTF8Encoding(false), 4096, true);
                _writer.AutoFlush = true;
                _pipe = p;
                _lastStateTick = 0;
                Action<bool> h = ConnectionChanged;
                if (h != null) h(true);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void Disconnect()
        {
            NamedPipeClientStream p = _pipe;
            _pipe = null;
            _reader = null;
            _writer = null;
            if (p != null)
            {
                try { p.Dispose(); } catch { }
                Action<bool> h = ConnectionChanged;
                if (h != null) h(false);
            }
        }

        private void Reply(PendingCommand pc, string resp)
        {
            Action<string> cb = pc.Callback;
            if (cb != null)
            {
                try { cb(resp); } catch { }
            }
        }

        private void HandleState(string resp)
        {
            if (resp == null) return;
            if (resp.StartsWith("OK|", StringComparison.Ordinal))
            {
                string json = resp.Substring(3);
                GameState st = new GameState();
                st.Connected = true;
                st.God = Json.Int(json, "god") != 0;
                st.Carry = Json.Int(json, "carry") != 0;
                st.Stack = Json.Int(json, "stack") != 0;
                st.Train = Json.Int(json, "train");
                st.Money = Json.Long(json, "money");
                st.Chars = Json.Int(json, "chars");
                st.Research = Json.Str(json, "research");
                st.Player = Json.Str(json, "player");
                st.Event = Json.Str(json, "event");
                Action<GameState> h = StateReceived;
                if (h != null) h(st);
            }
        }
    }

    internal static class Json
    {
        public static int Int(string json, string key)
        {
            string s = Raw(json, key);
            if (s == null) return 0;
            int v;
            return int.TryParse(s, out v) ? v : 0;
        }

        public static long Long(string json, string key)
        {
            string s = Raw(json, key);
            if (s == null) return 0;
            long v;
            return long.TryParse(s, out v) ? v : 0;
        }

        private static string Raw(string json, string key)
        {
            string marker = "\"" + key + "\":";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return null;
            i += marker.Length;
            int j = i;
            while (j < json.Length && (char.IsDigit(json[j]) || json[j] == '-')) j++;
            if (j == i) return null;
            return json.Substring(i, j - i);
        }

        public static string Str(string json, string key)
        {
            string marker = "\"" + key + "\":\"";
            int i = json.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return "";
            i += marker.Length;
            StringBuilder sb = new StringBuilder();
            while (i < json.Length)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char n = json[i + 1];
                    if (n == 'n') sb.Append('\n');
                    else if (n == 'r') sb.Append('\r');
                    else if (n == 't') sb.Append('\t');
                    else sb.Append(n);
                    i += 2;
                    continue;
                }
                if (c == '"') break;
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ mod installer

    internal static class ModInstaller
    {
        public const string ModId = "KenshiTrainer";

        public static string FindKenshiPath()
        {
            // 1. Meitou launcher settings
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string lj = Path.Combine(Path.Combine(local, "Meitou"), "launcher.json");
                if (File.Exists(lj))
                {
                    string text = File.ReadAllText(lj, Encoding.UTF8);
                    string p = Json.Str(text, "KenshiPath");
                    if (IsKenshiDir(p)) return p;
                }
            }
            catch { }

            // 2. environment
            try
            {
                string env = Environment.GetEnvironmentVariable("KENSHI_PATH");
                if (IsKenshiDir(env)) return env;
            }
            catch { }

            // 3. this exe's folder and parents
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
                {
                    if (IsKenshiDir(dir)) return dir;
                    DirectoryInfo parent = Directory.GetParent(dir.TrimEnd('\\', '/'));
                    if (parent == null) break;
                    dir = parent.FullName;
                }
            }
            catch { }

            // 4. common Steam locations + registry
            List<string> candidates = new List<string>();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (k != null)
                    {
                        string sp = k.GetValue("SteamPath") as string;
                        if (!string.IsNullOrEmpty(sp))
                        {
                            candidates.Add(Path.Combine(sp, "steamapps", "common", "Kenshi"));
                            candidates.Add(Path.Combine(sp, "SteamApps", "common", "Kenshi"));
                        }
                    }
                }
            }
            catch { }
            candidates.Add(@"C:\Program Files (x86)\Steam\steamapps\common\Kenshi");
            candidates.Add(@"C:\Program Files\Steam\steamapps\common\Kenshi");
            candidates.Add(@"D:\SteamLibrary\steamapps\common\Kenshi");
            candidates.Add(@"E:\SteamLibrary\steamapps\common\Kenshi");
            candidates.Add(@"D:\Steam\steamapps\common\Kenshi");
            foreach (string c in candidates)
            {
                if (IsKenshiDir(c)) return c;
            }
            return null;
        }

        public static bool IsKenshiDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                return Directory.Exists(Path.Combine(dir, "mods")) && Directory.Exists(Path.Combine(dir, "data"));
            }
            catch { return false; }
        }

        private static byte[] ReadResource(string name)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        private static bool WriteIfChanged(string path, byte[] data)
        {
            try
            {
                if (File.Exists(path))
                {
                    byte[] cur = File.ReadAllBytes(path);
                    if (cur.Length == data.Length)
                    {
                        bool same = true;
                        for (int i = 0; i < cur.Length; i++)
                        {
                            if (cur[i] != data[i]) { same = false; break; }
                        }
                        if (same) return false;
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, data);
                return true;
            }
            catch
            {
                throw;
            }
        }

        // returns a short status message; throws on failure
        public static string Install(string kenshiPath)
        {
            string modDir = Path.Combine(Path.Combine(kenshiPath, "mods"), ModId);
            Directory.CreateDirectory(modDir);

            bool changed = false;
            string[] files = new string[] { "KenshiTrainer.dll", "meitou.json", "KenshiTrainer.mod" };
            foreach (string f in files)
            {
                byte[] data = ReadResource(f);
                if (data == null) throw new Exception("缺少内嵌资源: " + f);
                if (WriteIfChanged(Path.Combine(modDir, f), data)) changed = true;
            }

            bool cfgChanged = false;

            // data/mods.cfg: append "KenshiTrainer.mod" if missing
            string cfgPath = Path.Combine(Path.Combine(kenshiPath, "data"), "mods.cfg");
            if (File.Exists(cfgPath))
            {
                byte[] raw = File.ReadAllBytes(cfgPath);
                string text = Encoding.Default.GetString(raw);
                if (!HasLine(text, ModId + ".mod"))
                {
                    try
                    {
                        string backup = cfgPath + ".bak_kenshitrainer";
                        if (!File.Exists(backup)) File.Copy(cfgPath, backup, false);
                    }
                    catch { }
                    string sep = "";
                    if (raw.Length > 0 && raw[raw.Length - 1] != (byte)'\n') sep = "\r\n";
                    byte[] add = Encoding.ASCII.GetBytes(sep + ModId + ".mod\r\n");
                    byte[] merged = new byte[raw.Length + add.Length];
                    Buffer.BlockCopy(raw, 0, merged, 0, raw.Length);
                    Buffer.BlockCopy(add, 0, merged, raw.Length, add.Length);
                    File.WriteAllBytes(cfgPath, merged);
                    cfgChanged = true;
                }
            }

            // data/__mods.list: mark as known (optional; used by the launcher)
            string listPath = Path.Combine(Path.Combine(kenshiPath, "data"), "__mods.list");
            if (File.Exists(listPath))
            {
                byte[] raw = File.ReadAllBytes(listPath);
                string text = Encoding.Default.GetString(raw);
                if (!HasLine(text, ModId))
                {
                    string sep = "";
                    if (raw.Length > 0 && raw[raw.Length - 1] != (byte)'\n') sep = "\r\n";
                    byte[] add = Encoding.ASCII.GetBytes(sep + ModId + "\r\n");
                    byte[] merged = new byte[raw.Length + add.Length];
                    Buffer.BlockCopy(raw, 0, merged, 0, raw.Length);
                    Buffer.BlockCopy(add, 0, merged, raw.Length, add.Length);
                    File.WriteAllBytes(listPath, merged);
                }
            }

            if (changed || cfgChanged) return "Mod 已安装并启用（重启游戏后生效）";
            return "Mod 已是最新";
        }

        private static bool HasLine(string text, string line)
        {
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() == line) return true;
            }
            return false;
        }
    }

    // ------------------------------------------------------------------ custom controls

    internal static class Gfx
    {
        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            if (d <= 0)
            {
                p.AddRectangle(r);
                return p;
            }
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    internal sealed class ToggleSwitch : Control
    {
        private const int AnimMs = 150;
        private bool _checked;
        private float _knobTo;
        private float _knobFrom;
        private float _knobPos;
        private int _animStart;
        private System.Windows.Forms.Timer _animTimer;

        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return _checked; }
            set { SetChecked(value, false); }
        }

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable, true);
            Size = new Size(54, 25);
            Cursor = Cursors.Hand;
            TabStop = true;
            BackColor = Color.FromArgb(247, 250, 253);
            _animTimer = new System.Windows.Forms.Timer();
            _animTimer.Interval = 15;
            _animTimer.Tick += delegate { StepAnimation(); };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _animTimer != null)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                _animTimer = null;
            }
            base.Dispose(disposing);
        }

        private void SetChecked(bool v, bool raise)
        {
            if (_checked == v) return;
            _checked = v;
            StartAnimation(v);
            Invalidate();
            if (raise)
            {
                EventHandler h = CheckedChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        private void StartAnimation(bool to)
        {
            _knobFrom = _knobPos;
            _knobTo = to ? 1f : 0f;
            _animStart = Environment.TickCount;
            if (_animTimer != null && !_animTimer.Enabled) _animTimer.Start();
        }

        private void StepAnimation()
        {
            int elapsed = unchecked(Environment.TickCount - _animStart);
            float t = elapsed >= AnimMs ? 1f : (elapsed <= 0 ? 0f : (float)elapsed / AnimMs);
            // ease-out cubic
            float eased = 1f - (1f - t) * (1f - t) * (1f - t);
            _knobPos = _knobFrom + (_knobTo - _knobFrom) * eased;
            if (t >= 1f)
            {
                _knobPos = _knobTo;
                if (_animTimer != null) _animTimer.Stop();
            }
            Invalidate();
        }

        private static int Lerp(int a, int b, float t)
        {
            int v = (int)Math.Round(a + (b - a) * t);
            if (v < 0) return 0;
            if (v > 255) return 255;
            return v;
        }

        private static Color Blend(Color a, Color b, float t)
        {
            return Color.FromArgb(Lerp(a.R, b.R, t), Lerp(a.G, b.G, t), Lerp(a.B, b.B, t));
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled) SetChecked(!_checked, true);
            base.OnClick(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                if (Enabled) SetChecked(!_checked, true);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(1, 1, Width - 3, Height - 3);
            int radius = r.Height / 2;
            float p = _knobPos;
            if (p < 0f) p = 0f;
            if (p > 1f) p = 1f;
            Color top, bottom, border;
            if (!Enabled)
            {
                top = Color.FromArgb(224, 226, 229);
                bottom = Color.FromArgb(210, 212, 216);
                border = Color.FromArgb(186, 188, 192);
            }
            else
            {
                // 在“关”和“开”两套配色之间随滑块位置插值，形成平滑过渡
                Color offTop = Color.FromArgb(196, 200, 206);
                Color offBottom = Color.FromArgb(164, 168, 174);
                Color offBorder = Color.FromArgb(126, 130, 136);
                Color onTop = Color.FromArgb(64, 150, 230);
                Color onBottom = Color.FromArgb(28, 104, 188);
                Color onBorder = Color.FromArgb(18, 78, 148);
                top = Blend(offTop, onTop, p);
                bottom = Blend(offBottom, onBottom, p);
                border = Blend(offBorder, onBorder, p);
            }
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(r, top, bottom, LinearGradientMode.Vertical))
                    g.FillPath(b, path);
                using (Pen pen = new Pen(border, 1f))
                    g.DrawPath(pen, path);
            }
            int knob = r.Height - 4;
            int kxLeft = r.Left + 2;
            int kxRight = r.Right - knob - 2;
            int kx = (int)Math.Round(kxLeft + (kxRight - kxLeft) * p);
            Rectangle kr = new Rectangle(kx, r.Top + 2, knob, knob);
            using (GraphicsPath kp = Gfx.RoundRect(kr, knob / 2))
            {
                Color ktop = Enabled ? Color.White : Color.FromArgb(240, 240, 240);
                Color kbot = Enabled ? Color.FromArgb(224, 230, 236) : Color.FromArgb(214, 214, 214);
                using (LinearGradientBrush kb = new LinearGradientBrush(kr, ktop, kbot, LinearGradientMode.Vertical))
                    g.FillPath(kb, kp);
                using (Pen pen = new Pen(Color.FromArgb(120, 132, 144), 1f))
                    g.DrawPath(pen, kp);
            }
            if (Focused)
            {
                using (Pen fp = new Pen(Color.FromArgb(60, 130, 200), 1f))
                {
                    fp.DashStyle = DashStyle.Dot;
                    g.DrawRectangle(fp, 0, 0, Width - 1, Height - 1);
                }
            }
        }
    }

    internal sealed class Win7Button : Control
    {
        private bool _hover;
        private bool _down;
        private bool _accent;

        public bool Accent
        {
            get { return _accent; }
            set { _accent = value; Invalidate(); }
        }

        public Win7Button()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable | ControlStyles.StandardClick, true);
            Size = new Size(140, 30);
            Cursor = Cursors.Hand;
            TabStop = true;
            Font = Theme.FontBold;
            BackColor = Color.FromArgb(247, 250, 253);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hover = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = false;
            _down = false;
            Invalidate();
            base.OnMouseLeave(e);
        }


        protected override void OnMouseUp(MouseEventArgs e)
        {
            _down = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnClick(EventArgs e)
        {
            Dbg.Log("Win7Button.OnClick " + Text + " enabled=" + Enabled);
            if (Enabled) base.OnClick(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); }
            Dbg.Log("Win7Button.OnMouseDown " + Text);
            base.OnMouseDown(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                if (Enabled) OnClick(EventArgs.Empty);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            Invalidate();
            base.OnLostFocus(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color top, bottom, border, text;
            if (!Enabled)
            {
                top = Color.FromArgb(244, 245, 247);
                bottom = Color.FromArgb(232, 234, 238);
                border = Color.FromArgb(190, 194, 200);
                text = Color.FromArgb(150, 154, 160);
            }
            else if (_down)
            {
                top = Color.FromArgb(190, 224, 246);
                bottom = Color.FromArgb(160, 208, 240);
                border = Color.FromArgb(40, 100, 160);
                text = Color.FromArgb(20, 40, 60);
            }
            else if (_hover)
            {
                top = Color.FromArgb(238, 248, 253);
                bottom = Color.FromArgb(208, 236, 251);
                border = Color.FromArgb(60, 127, 177);
                text = Color.FromArgb(20, 40, 60);
            }
            else if (_accent)
            {
                top = Color.FromArgb(240, 248, 254);
                bottom = Color.FromArgb(210, 231, 248);
                border = Color.FromArgb(60, 127, 177);
                text = Color.FromArgb(20, 40, 60);
            }
            else
            {
                top = Color.FromArgb(250, 252, 254);
                bottom = Color.FromArgb(232, 240, 248);
                border = Color.FromArgb(125, 162, 206);
                text = Color.FromArgb(20, 40, 60);
            }
            using (GraphicsPath path = Gfx.RoundRect(r, 3))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), top, bottom, LinearGradientMode.Vertical))
                    g.FillPath(b, path);
                using (Pen pen = new Pen(border, 1f))
                    g.DrawPath(pen, path);
            }
            Rectangle tr = new Rectangle(4, 0, Width - 8, Height);
            TextRenderer.DrawText(g, Text, Font, tr, text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (Focused && Enabled)
            {
                using (Pen fp = new Pen(Color.FromArgb(60, 130, 200), 1f))
                {
                    fp.DashStyle = DashStyle.Dot;
                    g.DrawRectangle(fp, 2, 2, Width - 5, Height - 5);
                }
            }
        }
    }

    internal sealed class SectionPanel : Panel
    {
        public string Caption = "";

        public SectionPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(247, 250, 253);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 8, Width - 1, Height - 9);
            using (GraphicsPath path = Gfx.RoundRect(r, 5))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(247, 250, 253)))
                    g.FillPath(b, path);
                using (Pen pen = new Pen(Color.FromArgb(172, 191, 212), 1f))
                    g.DrawPath(pen, path);
            }
            if (!string.IsNullOrEmpty(Caption))
            {
                Size ts = TextRenderer.MeasureText(g, Caption, Theme.FontBold);
                Rectangle bg = new Rectangle(12, 0, ts.Width + 8, ts.Height);
                using (SolidBrush b = new SolidBrush(BackColor))
                    g.FillRectangle(b, bg);
                TextRenderer.DrawText(g, Caption, Theme.FontBold, new Point(16, 0), Color.FromArgb(38, 84, 138));
            }
        }
    }

    internal static class Theme
    {
        public static readonly Font FontBase;
        public static readonly Font FontBold;
        public static readonly Font FontSmall;
        public static readonly Font FontTitle;
        public static readonly Font FontSub;

        static Theme()
        {
            string name = "Microsoft YaHei UI";
            try
            {
                FontFamily ff = new FontFamily(name);
                FontBase = new Font(ff, 9f, FontStyle.Regular);
                FontBold = new Font(ff, 9f, FontStyle.Bold);
                FontSmall = new Font(ff, 8.25f, FontStyle.Regular);
                FontTitle = new Font(ff, 15f, FontStyle.Bold);
                FontSub = new Font(ff, 8.5f, FontStyle.Regular);
            }
            catch
            {
                FontBase = new Font("SimSun", 9f);
                FontBold = new Font("SimSun", 9f, FontStyle.Bold);
                FontSmall = new Font("SimSun", 8f);
                FontTitle = new Font("SimSun", 14f, FontStyle.Bold);
                FontSub = new Font("SimSun", 8.5f);
            }
        }
    }

    // ------------------------------------------------------------------ form

    internal sealed class MainForm : Form
    {
        private readonly TrainerPipe _pipe = new TrainerPipe();
        private string _kenshiPath;

        private ToggleSwitch _tgGod;
        private ToggleSwitch _tgCarry;
        private ToggleSwitch _tgStack;
        private ToggleSwitch _tgTrain10;
        private ToggleSwitch _tgTrain100;
        private Win7Button _btnBuild;
        private Win7Button _btnResearch;
        private Win7Button _btnMoney;
        private Win7Button _btnFixHp;
        private Win7Button _btnHunger;
        private Win7Button _btnInstall;
        private Win7Button _btnPath;

        private Label _lblConn;
        private Label _lblMoney;
        private Label _lblPlayer;
        private Label _lblResearch;
        private Label _lblMessage;
        private Label _lblPath;
        private Label _lblGodState;
        private Label _lblCarryState;
        private Label _lblStackState;
        private Label _lblTrain10State;
        private Label _lblTrain100State;

        private bool _connected;
        private bool _suppressEvents;
        private string _lastMessage = "";

        public MainForm()
        {
            Text = "Kenshi 修改器 — Meitou";
            ClientSize = new Size(492, 780);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(216, 228, 242);
            Font = Theme.FontBase;
            DoubleBuffered = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();

            _kenshiPath = ModInstaller.FindKenshiPath();
            ShowPath();
            AutoInstall();

            _pipe.ConnectionChanged += OnConnectionChanged;
            _pipe.StateReceived += OnStateReceived;
            _pipe.Info += OnPipeInfo;
            _pipe.Start();

            FormClosing += OnFormClosing;
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            _pipe.Stop();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (LinearGradientBrush b = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), Color.FromArgb(226, 237, 248), Color.FromArgb(198, 214, 234), LinearGradientMode.Vertical))
            {
                e.Graphics.FillRectangle(b, ClientRectangle);
            }
        }

        private void BuildUi()
        {
            // -------- header
            Panel header = new Panel();
            header.Location = new Point(0, 0);
            header.Size = new Size(492, 62);
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                Rectangle hr = new Rectangle(0, 0, header.Width, header.Height);
                using (LinearGradientBrush b = new LinearGradientBrush(hr, Color.FromArgb(46, 108, 170), Color.FromArgb(92, 155, 214), LinearGradientMode.Vertical))
                    e.Graphics.FillRectangle(b, hr);
                using (Pen p = new Pen(Color.FromArgb(30, 80, 136), 1f))
                    e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
                // small Win7-style app glyph
                Rectangle ic = new Rectangle(16, 14, 34, 34);
                using (GraphicsPath gp = Gfx.RoundRect(ic, 6))
                using (LinearGradientBrush ib = new LinearGradientBrush(ic, Color.FromArgb(250, 252, 255), Color.FromArgb(200, 222, 244), LinearGradientMode.Vertical))
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.FillPath(ib, gp);
                    using (Pen pen = new Pen(Color.FromArgb(160, 190, 220), 1f)) e.Graphics.DrawPath(pen, gp);
                }
                using (Pen pen = new Pen(Color.FromArgb(40, 90, 150), 2f))
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.DrawLine(pen, 26, 39, 41, 22);   // blade
                    e.Graphics.DrawLine(pen, 25, 31, 32, 31);   // guard
                }
                TextRenderer.DrawText(e.Graphics, "Kenshi 修改器", Theme.FontTitle, new Point(62, 10), Color.White);
                TextRenderer.DrawText(e.Graphics, "Meitou Launcher · Kenshi 1.0.68 (Newland) · 仅单人游戏", Theme.FontSub, new Point(64, 38), Color.FromArgb(222, 236, 250));
            };
            Controls.Add(header);

            // -------- group: toggles
            SectionPanel g1 = new SectionPanel();
            g1.Caption = "开关";
            g1.Location = new Point(14, 72);
            g1.Size = new Size(464, 304);
            Controls.Add(g1);

            _tgGod = AddToggleRow(g1, 16, "无敌模式（全队）", "全队所有己方成员受到的伤害归零：近战、弩箭、酸雨、火、毒", out _lblGodState);
            _tgCarry = AddToggleRow(g1, 68, "取消重量限制（全队）", "全队成员无视负重：跑速/战斗/训练不受背包重量影响", out _lblCarryState);
            _tgStack = AddToggleRow(g1, 120, "物品叠到 99（当前角色）", "当前角色物品栏中数量 ≥ 2 的物品堆叠改为 99（持续生效）", out _lblStackState);
            _tgTrain10 = AddToggleRow(g1, 172, "训练 10 倍（当前选中角色）", "当前选中角色获得的全部技能经验 ×10（与 100 倍互斥）", out _lblTrain10State);
            _tgTrain100 = AddToggleRow(g1, 224, "训练 100 倍（当前选中角色）", "当前选中角色获得的全部技能经验 ×100（与 10 倍互斥）", out _lblTrain100State);

            _tgGod.CheckedChanged += delegate { if (!_suppressEvents) SetToggle("god", _tgGod.Checked); };
            _tgCarry.CheckedChanged += delegate { if (!_suppressEvents) SetToggle("carry", _tgCarry.Checked); };
            _tgStack.CheckedChanged += delegate { if (!_suppressEvents) SetToggle("stack", _tgStack.Checked); };
            _tgTrain10.CheckedChanged += delegate { if (!_suppressEvents) OnTrainToggle(true); };
            _tgTrain100.CheckedChanged += delegate { if (!_suppressEvents) OnTrainToggle(false); };

            // -------- group: buttons
            SectionPanel g2 = new SectionPanel();
            g2.Caption = "立即操作";
            g2.Location = new Point(14, 384);
            g2.Size = new Size(464, 236);
            Controls.Add(g2);

            _btnBuild = AddButtonRow(g2, 14, "立即完成建筑", "立即建完所有己方未完工工地（不消耗材料）", true);
            _btnResearch = AddButtonRow(g2, 56, "立即研究", "立即完成当前正在研究的课题", false);
            _btnMoney = AddButtonRow(g2, 98, "加钱 +10000", "玩家金钱增加 10000（可重复点击）", false);
            _btnFixHp = AddButtonRow(g2, 140, "修复溢出血量", "全队每个部位超过上限的血量夹回上限（修复旧修改器遗留的 999999）", false);
            _btnHunger = AddButtonRow(g2, 182, "填满饱食度", "一键把小队所有角色的饱食度填满（不受饥饿影响）", false);

            _btnBuild.Click += delegate { Press("build"); };
            _btnResearch.Click += delegate { Press("research"); };
            _btnMoney.Click += delegate { Press("money"); };
            _btnFixHp.Click += delegate { Press("fixhp"); };
            _btnHunger.Click += delegate { Press("hunger"); };

            // -------- group: status
            SectionPanel g3 = new SectionPanel();
            g3.Caption = "状态";
            g3.Location = new Point(14, 628);
            g3.Size = new Size(464, 104);
            Controls.Add(g3);

            _lblConn = new Label();
            _lblConn.AutoSize = true;
            _lblConn.BackColor = Color.FromArgb(247, 250, 253);
            _lblConn.Font = Theme.FontBold;
            _lblConn.Location = new Point(16, 20);
            _lblConn.Text = "● 未连接游戏";
            _lblConn.ForeColor = Color.FromArgb(160, 60, 60);
            g3.Controls.Add(_lblConn);

            _lblMoney = MakeInfoLabel(g3, 16, 40);
            _lblPlayer = MakeInfoLabel(g3, 196, 40);
            _lblResearch = MakeInfoLabel(g3, 16, 58);
            _lblMoney.Text = "金钱: --";
            _lblPlayer.Text = "当前角色: --";
            _lblResearch.Text = "正在研究: --";

            _lblMessage = new Label();
            _lblMessage.AutoSize = false;
            _lblMessage.Location = new Point(16, 78);
            _lblMessage.Size = new Size(436, 18);
            _lblMessage.BackColor = Color.FromArgb(247, 250, 253);
            _lblMessage.ForeColor = Color.FromArgb(70, 90, 110);
            _lblMessage.Font = Theme.FontSmall;
            _lblMessage.AutoEllipsis = true;
            _lblMessage.Text = "";
            g3.Controls.Add(_lblMessage);

            // -------- footer
            _btnInstall = new Win7Button();
            _btnInstall.Text = "安装 / 修复 Mod";
            _btnInstall.Location = new Point(14, 740);
            _btnInstall.Size = new Size(132, 28);
            _btnInstall.Font = Theme.FontBase;
            _btnInstall.Click += delegate { AutoInstall(); };
            Controls.Add(_btnInstall);

            _btnPath = new Win7Button();
            _btnPath.Text = "选择游戏目录…";
            _btnPath.Location = new Point(152, 740);
            _btnPath.Size = new Size(120, 28);
            _btnPath.Font = Theme.FontBase;
            _btnPath.Click += delegate { ChoosePath(); };
            Controls.Add(_btnPath);

            _lblPath = new Label();
            _lblPath.AutoSize = false;
            _lblPath.Location = new Point(280, 740);
            _lblPath.Size = new Size(198, 28);
            _lblPath.TextAlign = ContentAlignment.MiddleRight;
            _lblPath.Font = Theme.FontSmall;
            _lblPath.ForeColor = Color.FromArgb(70, 90, 110);
            _lblPath.AutoEllipsis = true;
            Controls.Add(_lblPath);

            EnableControls(false);
        }

        private Label MakeInfoLabel(Control parent, int x, int y)
        {
            Label l = new Label();
            l.AutoSize = true;
            l.BackColor = Color.FromArgb(247, 250, 253);
            l.Font = Theme.FontBase;
            l.ForeColor = Color.FromArgb(30, 50, 70);
            l.Location = new Point(x, y);
            parent.Controls.Add(l);
            return l;
        }

        private ToggleSwitch AddToggleRow(Control parent, int y, string title, string desc, out Label stateLabel)
        {
            ToggleSwitch tg = new ToggleSwitch();
            tg.Location = new Point(16, y + 3);
            parent.Controls.Add(tg);

            Label l1 = new Label();
            l1.AutoSize = true;
            l1.BackColor = Color.FromArgb(247, 250, 253);
            l1.Font = Theme.FontBold;
            l1.ForeColor = Color.FromArgb(24, 44, 66);
            l1.Location = new Point(82, y);
            l1.Text = title;
            parent.Controls.Add(l1);

            Label l2 = new Label();
            l2.AutoSize = false;
            l2.BackColor = Color.FromArgb(247, 250, 253);
            l2.Font = Theme.FontSmall;
            l2.ForeColor = Color.FromArgb(96, 112, 128);
            l2.Location = new Point(82, y + 19);
            l2.Size = new Size(320, 18);
            l2.AutoEllipsis = true;
            l2.Text = desc;
            parent.Controls.Add(l2);

            stateLabel = new Label();
            stateLabel.AutoSize = false;
            stateLabel.Size = new Size(44, 18);
            stateLabel.TextAlign = ContentAlignment.MiddleRight;
            stateLabel.BackColor = Color.FromArgb(247, 250, 253);
            stateLabel.Font = Theme.FontSmall;
            stateLabel.ForeColor = Color.FromArgb(120, 130, 140);
            stateLabel.Location = new Point(408, y + 4);
            stateLabel.Text = "关闭";
            parent.Controls.Add(stateLabel);

            return tg;
        }

        private Win7Button AddButtonRow(Control parent, int y, string title, string desc, bool accent)
        {
            Win7Button b = new Win7Button();
            b.Text = title;
            b.Accent = accent;
            b.Location = new Point(16, y);
            b.Size = new Size(132, 30);
            parent.Controls.Add(b);

            Label l = new Label();
            l.AutoSize = false;
            l.BackColor = Color.FromArgb(247, 250, 253);
            l.Font = Theme.FontSmall;
            l.ForeColor = Color.FromArgb(96, 112, 128);
            l.Location = new Point(160, y + 6);
            l.Size = new Size(290, 18);
            l.AutoEllipsis = true;
            l.Text = desc;
            parent.Controls.Add(l);
            return b;
        }

        // ---------------------------------------------------------- installer

        private void ShowPath()
        {
            _lblPath.Text = string.IsNullOrEmpty(_kenshiPath) ? "未找到游戏目录" : _kenshiPath;
        }

        private void ChoosePath()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择 Kenshi 游戏根目录（包含 data、mods 文件夹）";
                if (!string.IsNullOrEmpty(_kenshiPath)) dlg.SelectedPath = _kenshiPath;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    if (ModInstaller.IsKenshiDir(dlg.SelectedPath))
                    {
                        _kenshiPath = dlg.SelectedPath;
                        ShowPath();
                        AutoInstall();
                    }
                    else
                    {
                        _lastMessage = "所选目录不是 Kenshi 根目录（缺少 data 或 mods 文件夹）";
                        SetMessage(_lastMessage, true);
                    }
                }
            }
        }

        private void AutoInstall()
        {
            if (string.IsNullOrEmpty(_kenshiPath))
            {
                SetMessage("未找到 Kenshi / Meitou 目录，请点击“选择游戏目录…”", true);
                return;
            }
            try
            {
                string msg = ModInstaller.Install(_kenshiPath);
                _lastMessage = msg;
                SetMessage(msg, false);
            }
            catch (Exception ex)
            {
                _lastMessage = "安装 Mod 失败: " + ex.Message;
                SetMessage(_lastMessage, true);
            }
        }

        // ---------------------------------------------------------- pipe events

        private void OnConnectionChanged(bool connected)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate { ApplyConnection(connected); });
            }
            catch { }
        }

        private void OnStateReceived(GameState st)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate { ApplyState(st); });
            }
            catch { }
        }

        private void OnPipeInfo(string text)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)delegate { SetMessage(text, false); });
            }
            catch { }
        }

        private void ApplyConnection(bool connected)
        {
            Dbg.Log("ApplyConnection " + connected);
            _connected = connected;
            if (connected)
            {
                _lblConn.Text = "● 已连接游戏";
                _lblConn.ForeColor = Color.FromArgb(30, 130, 50);
            }
            else
            {
                _lblConn.Text = "● 未连接游戏";
                _lblConn.ForeColor = Color.FromArgb(160, 60, 60);
                _lblMoney.Text = "金钱: --";
                _lblPlayer.Text = "当前角色: --";
                _lblResearch.Text = "正在研究: --";
            }
            EnableControls(connected);
        }

        private void ApplyState(GameState st)
        {
            if (!_connected) ApplyConnection(true);
            _suppressEvents = true;
            try
            {
                _tgGod.Checked = st.God;
                _tgCarry.Checked = st.Carry;
                _tgStack.Checked = st.Stack;
                _tgTrain10.Checked = st.Train == 10;
                _tgTrain100.Checked = st.Train == 100;
            }
            finally
            {
                _suppressEvents = false;
            }
            _lblGodState.Text = st.God ? "开启" : "关闭";
            _lblCarryState.Text = st.Carry ? "开启" : "关闭";
            _lblStackState.Text = st.Stack ? "开启" : "关闭";
            _lblTrain10State.Text = st.Train == 10 ? "开启" : "关闭";
            _lblTrain100State.Text = st.Train == 100 ? "开启" : "关闭";
            UpdateToggleColors();

            _lblMoney.Text = "金钱: " + st.Money.ToString("N0");
            _lblPlayer.Text = "当前角色: " + (string.IsNullOrEmpty(st.Player) ? "--" : st.Player);
            _lblResearch.Text = "正在研究: " + (string.IsNullOrEmpty(st.Research) ? "无" : st.Research);
            if (!string.IsNullOrEmpty(st.Event) && st.Event != _lastMessage)
            {
                _lastMessage = st.Event;
                SetMessage(st.Event, false);
            }
        }

        private void UpdateToggleColors()
        {
            _lblGodState.ForeColor = _tgGod.Checked ? Color.FromArgb(30, 130, 50) : Color.FromArgb(120, 130, 140);
            _lblCarryState.ForeColor = _tgCarry.Checked ? Color.FromArgb(30, 130, 50) : Color.FromArgb(120, 130, 140);
            _lblStackState.ForeColor = _tgStack.Checked ? Color.FromArgb(30, 130, 50) : Color.FromArgb(120, 130, 140);
            _lblTrain10State.ForeColor = _tgTrain10.Checked ? Color.FromArgb(30, 130, 50) : Color.FromArgb(120, 130, 140);
            _lblTrain100State.ForeColor = _tgTrain100.Checked ? Color.FromArgb(30, 130, 50) : Color.FromArgb(120, 130, 140);
        }

        private void EnableControls(bool on)
        {
            _tgGod.Enabled = on;
            _tgCarry.Enabled = on;
            _tgStack.Enabled = on;
            _tgTrain10.Enabled = on;
            _tgTrain100.Enabled = on;
            _btnBuild.Enabled = on;
            _btnResearch.Enabled = on;
            _btnMoney.Enabled = on;
            _btnFixHp.Enabled = on;
            _btnHunger.Enabled = on;
        }

        private void SetMessage(string text, bool error)
        {
            _lblMessage.Text = text ?? "";
            _lblMessage.ForeColor = error ? Color.FromArgb(170, 50, 50) : Color.FromArgb(70, 90, 110);
        }

        // ---------------------------------------------------------- actions

        private void SetToggle(string key, bool on)
        {
            UpdateToggleColors();
            _pipe.Send("SET " + key + " " + (on ? "1" : "0"), delegate(string reply)
            {
                if (IsDisposed) return;
                try { BeginInvoke((Action)delegate { if (!reply.StartsWith("OK", StringComparison.Ordinal)) SetMessage("设置失败: " + reply, true); }); }
                catch { }
            });
        }

        // 10 倍 / 100 倍训练互斥：开启一个时自动关闭另一个
        private void OnTrainToggle(bool is10)
        {
            ToggleSwitch self = is10 ? _tgTrain10 : _tgTrain100;
            ToggleSwitch other = is10 ? _tgTrain100 : _tgTrain10;
            int mult = 0;
            if (self.Checked)
            {
                if (other.Checked)
                {
                    _suppressEvents = true;
                    try { other.Checked = false; }
                    finally { _suppressEvents = false; }
                }
                mult = is10 ? 10 : 100;
            }
            UpdateToggleColors();
            _lblTrain10State.Text = _tgTrain10.Checked ? "开启" : "关闭";
            _lblTrain100State.Text = _tgTrain100.Checked ? "开启" : "关闭";
            _pipe.Send("SET train " + mult, delegate(string reply)
            {
                if (IsDisposed) return;
                try { BeginInvoke((Action)delegate { if (!reply.StartsWith("OK", StringComparison.Ordinal)) SetMessage("设置失败: " + reply, true); }); }
                catch { }
            });
        }

        private void Press(string what)
        {
            Dbg.Log("MainForm.Press " + what + " connected=" + _connected);
            if (!_connected) return;
            _pipe.Send("PRESS " + what, delegate(string reply)
            {
                Dbg.Log("Press reply: " + reply);
                if (IsDisposed) return;
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        string text = reply ?? "";
                        bool error = !text.StartsWith("OK|", StringComparison.Ordinal);
                        if (text.StartsWith("OK|", StringComparison.Ordinal)) text = text.Substring(3);
                        else if (text.StartsWith("ERR|", StringComparison.Ordinal)) text = text.Substring(4);
                        _lastMessage = text;
                        SetMessage(text, error);
                    });
                }
                catch { }
            });
        }
    }
}
