// =====================================================================
//  KeyHud - keystroke HUD overlay for Rhino 5 / Matrix 9
//  Target: .NET Framework 4.8, RhinoCommon 5.x, C# 4 syntax only
//  (no ?. / $"" / nameof / expression-bodied members)
//
//  Project setup:
//   * Class Library, output extension renamed to .rhp
//   * References: RhinoCommon.dll (Copy Local = False),
//                 System.Drawing, System.Windows.Forms
//   * AssemblyInfo.cs must contain a plugin GUID, e.g.
//       [assembly: Guid("7c1d9e52-4b3a-4f86-a2d5-1e8f60b93c47")]
//
//  Commands:
//   KeyHud          - toggle the overlay on/off
//   KeyHudSettings  - options (position, size, hold/fade timing, ...)
//
//  Approach:
//   * Keys     : thread-level WH_KEYBOARD hook on Rhino's UI thread.
//                Always calls CallNextHookEx, never swallows a key,
//                never takes focus.
//   * Drawing  : DisplayConduit.DrawForeground -> screen-space 2D.
//                The pill is pre-rendered with GDI+ (anti-aliased,
//                rounded, shadow, border) into a small bitmap and blitted
//                with DisplayPipeline.DrawBitmap. Nothing is added to
//                the document.
//   * Fade     : alpha is baked into 20 cached bitmaps (one per step),
//                a 16 ms WinForms timer requests redraws only while
//                the alpha step actually changes.
// =====================================================================

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.Commands;
using Rhino.Display;
using Rhino.Input;
using Rhino.Input.Custom;
using Rhino.PlugIns;

namespace KeyHud
{
    // -----------------------------------------------------------------
    //  Plug-in
    // -----------------------------------------------------------------
    public class KeyHudPlugIn : Rhino.PlugIns.PlugIn
    {
        public KeyHudPlugIn()
        {
            Instance = this;
        }

        public static KeyHudPlugIn Instance { get; private set; }

        protected override LoadReturnCode OnLoad(ref string errorMessage)
        {
            HudSettings.Load();
            KeyHudEngine.Init();
            return LoadReturnCode.Success;
        }

        protected override void OnShutdown()
        {
            KeyHudEngine.Shutdown();
            base.OnShutdown();
        }
    }

    // -----------------------------------------------------------------
    //  Commands
    // -----------------------------------------------------------------
    public class KeyHudCommand : Command
    {
        public override string EnglishName
        {
            get { return "KeyHud"; }
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            HudSettings.Enabled = !HudSettings.Enabled;
            HudSettings.Save();
            KeyHudEngine.Apply();
            RhinoApp.WriteLine("KeyHud: {0}", HudSettings.Enabled ? "ON" : "OFF");
            return Result.Success;
        }
    }

    public class KeyHudSettingsCommand : Command
    {
        public override string EnglishName
        {
            get { return "KeyHudSettings"; }
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            OptionToggle oEnabled = new OptionToggle(HudSettings.Enabled, "Off", "On");
            OptionToggle oActive = new OptionToggle(HudSettings.ActiveViewOnly, "AllViews", "ActiveOnly");
            OptionToggle oMods = new OptionToggle(HudSettings.ShowModifiers, "Hide", "Show");
            OptionToggle oChain = new OptionToggle(HudSettings.Chain, "Off", "On");
            OptionInteger oSize = new OptionInteger(HudSettings.FontSize, 10, 120);
            OptionInteger oHold = new OptionInteger(HudSettings.HoldMs, 100, 10000);
            OptionInteger oFade = new OptionInteger(HudSettings.FadeMs, 0, 5000);
            OptionInteger oOpacity = new OptionInteger(HudSettings.OpacityPct, 10, 100);
            OptionInteger oMargin = new OptionInteger(HudSettings.Margin, 0, 600);
            OptionInteger oChainMax = new OptionInteger(HudSettings.ChainMax, 1, 24);

            GetOption go = new GetOption();
            go.SetCommandPrompt("KeyHud settings (Enter to finish)");
            go.AcceptNothing(true);

            go.AddOptionToggle("Enabled", ref oEnabled);
            int posIdx = go.AddOptionList("Position", HudSettings.PositionNames, HudSettings.Position);
            int fontIdx = go.AddOptionList("Font", HudSettings.FontOptionNames, HudSettings.FontIndex);
            go.AddOptionInteger("Size", ref oSize);
            go.AddOptionInteger("HoldMs", ref oHold);
            go.AddOptionInteger("FadeMs", ref oFade);
            go.AddOptionInteger("OpacityPercent", ref oOpacity);
            go.AddOptionInteger("Margin", ref oMargin);
            go.AddOptionToggle("Views", ref oActive);
            go.AddOptionToggle("Modifiers", ref oMods);
            go.AddOptionToggle("Chain", ref oChain);
            go.AddOptionInteger("ChainMax", ref oChainMax);

            while (true)
            {
                GetResult res = go.Get();
                if (res != GetResult.Option)
                    break;

                int idx = go.OptionIndex();
                if (idx == posIdx)
                    HudSettings.Position = go.Option().CurrentListOptionIndex;
                else if (idx == fontIdx)
                    HudSettings.FontIndex = go.Option().CurrentListOptionIndex;

                HudSettings.Enabled = oEnabled.CurrentValue;
                HudSettings.ActiveViewOnly = oActive.CurrentValue;
                HudSettings.ShowModifiers = oMods.CurrentValue;
                HudSettings.Chain = oChain.CurrentValue;
                HudSettings.FontSize = oSize.CurrentValue;
                HudSettings.HoldMs = oHold.CurrentValue;
                HudSettings.FadeMs = oFade.CurrentValue;
                HudSettings.OpacityPct = oOpacity.CurrentValue;
                HudSettings.Margin = oMargin.CurrentValue;
                HudSettings.ChainMax = oChainMax.CurrentValue;
                HudSettings.Version++;

                KeyHudEngine.Apply();
                KeyHudEngine.Flash("A"); // live preview
            }

            HudSettings.Save();
            return Result.Success;
        }
    }

    // -----------------------------------------------------------------
    //  Settings (persisted per-user by Rhino)
    // -----------------------------------------------------------------
    internal static class HudSettings
    {
        public static bool Enabled = true;
        public static bool ActiveViewOnly = true;
        public static bool ShowModifiers = true;
        public static bool Chain = false;
        public static int Position = 0;      // index into PositionNames
        public static int FontIndex = 0;     // index into FontNames
        public static int FontSize = 24;     // pixels
        public static int HoldMs = 700;      // fully visible time
        public static int FadeMs = 450;      // fade-out time
        public static int Margin = 60;       // distance from viewport edge, px
        public static int OpacityPct = 78;   // pill background opacity
        public static int ChainMax = 8;      // max chars when Chain is on
        public static int Version = 0;       // bumped on change -> bitmap cache rebuild

        public static readonly string[] PositionNames = new string[]
        {
            "BottomCenter", "BottomLeft", "BottomRight",
            "TopCenter", "TopLeft", "TopRight", "Center"
        };

        public static readonly string[] FontNames = new string[]
        {
            "Segoe UI", "Consolas", "Calibri", "Arial"
        };

        public static readonly string[] FontOptionNames = new string[]
        {
            "SegoeUI", "Consolas", "Calibri", "Arial"
        };

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        public static void Load()
        {
            PersistentSettings s = KeyHudPlugIn.Instance.Settings;
            Enabled = s.GetBool("Enabled", Enabled);
            ActiveViewOnly = s.GetBool("ActiveViewOnly", ActiveViewOnly);
            ShowModifiers = s.GetBool("ShowModifiers", ShowModifiers);
            Chain = s.GetBool("Chain", Chain);
            Position = Clamp(s.GetInteger("Position", Position), 0, PositionNames.Length - 1);
            FontIndex = Clamp(s.GetInteger("FontIndex", FontIndex), 0, FontNames.Length - 1);
            FontSize = Clamp(s.GetInteger("FontSize", FontSize), 10, 120);
            HoldMs = Clamp(s.GetInteger("HoldMs", HoldMs), 100, 10000);
            FadeMs = Clamp(s.GetInteger("FadeMs", FadeMs), 0, 5000);
            Margin = Clamp(s.GetInteger("Margin", Margin), 0, 600);
            OpacityPct = Clamp(s.GetInteger("OpacityPct", OpacityPct), 10, 100);
            ChainMax = Clamp(s.GetInteger("ChainMax", ChainMax), 1, 24);
        }

        public static void Save()
        {
            PersistentSettings s = KeyHudPlugIn.Instance.Settings;
            s.SetBool("Enabled", Enabled);
            s.SetBool("ActiveViewOnly", ActiveViewOnly);
            s.SetBool("ShowModifiers", ShowModifiers);
            s.SetBool("Chain", Chain);
            s.SetInteger("Position", Position);
            s.SetInteger("FontIndex", FontIndex);
            s.SetInteger("FontSize", FontSize);
            s.SetInteger("HoldMs", HoldMs);
            s.SetInteger("FadeMs", FadeMs);
            s.SetInteger("Margin", Margin);
            s.SetInteger("OpacityPct", OpacityPct);
            s.SetInteger("ChainMax", ChainMax);
        }
    }

    // -----------------------------------------------------------------
    //  Engine: keyboard hook + timer + state + bitmap cache
    // -----------------------------------------------------------------
    internal static class KeyHudEngine
    {
        public const int Steps = 20; // alpha quantization for the fade

        // ---- Win32 ----
        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        private const int WH_KEYBOARD = 2;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        // ---- state ----
        private static HookProc _hookProc;   // keep delegate alive
        private static IntPtr _hook = IntPtr.Zero;
        private static System.Windows.Forms.Timer _timer;
        private static HudConduit _conduit;
        private static readonly System.Diagnostics.Stopwatch _clock = new System.Diagnostics.Stopwatch();

        private static string _text = "";
        private static bool _isChain;
        private static bool _visible;
        private static bool _dirty;
        private static long _startMs;
        private static long _lastKeyMs = -100000;
        private static int _lastStep = -1;

        // ---- bitmap cache ----
        private class CacheEntry
        {
            public Bitmap Bmp;
            public DisplayBitmap Dbm;
        }

        private static readonly Dictionary<int, CacheEntry> _cache = new Dictionary<int, CacheEntry>();
        private static string _cacheText = null;
        private static int _cacheVersion = -1;
        private static Size _cacheSize = Size.Empty;

        public static bool IsVisible
        {
            get { return _visible; }
        }

        // ---- lifetime ----
        public static void Init()
        {
            _clock.Start();
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 16;
            _timer.Tick += OnTick;
            _conduit = new HudConduit();
            Apply();
        }

        public static void Shutdown()
        {
            RemoveHook();
            if (_conduit != null) _conduit.Enabled = false;
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispose();
                _timer = null;
            }
            ClearCache();
        }

        public static void Apply()
        {
            if (HudSettings.Enabled)
            {
                InstallHook();
                _conduit.Enabled = true;
            }
            else
            {
                RemoveHook();
                _conduit.Enabled = false;
                _timer.Stop();
                _visible = false;
                ClearCache();
                RedrawViews();
            }
        }

        // ---- keyboard hook (thread-level, never blocks input) ----
        private static void InstallHook()
        {
            if (_hook != IntPtr.Zero) return;
            _hookProc = HookCallback;
            _hook = SetWindowsHookEx(WH_KEYBOARD, _hookProc, IntPtr.Zero, GetCurrentThreadId());
        }

        private static void RemoveHook()
        {
            if (_hook == IntPtr.Zero) return;
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
            _hookProc = null;
        }

        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    uint l = unchecked((uint)lParam.ToInt64());
                    bool released = (l & 0x80000000u) != 0;
                    bool repeat = (l & 0x40000000u) != 0;
                    if (!released)
                    {
                        int vk = wParam.ToInt32();
                        if (vk >= 0x41 && vk <= 0x5A) // A..Z
                            OnLetter((char)vk, repeat);
                    }
                }
                catch (Exception)
                {
                    // never let an exception escape a hook
                }
            }
            // always pass the key on untouched
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private static void OnLetter(char c, bool repeat)
        {
            bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
            bool alt = (GetKeyState(0x12) & 0x8000) != 0;
            bool shift = (GetKeyState(0x10) & 0x8000) != 0;
            long now = _clock.ElapsedMilliseconds;
            string text;
            bool chain = false;

            if ((ctrl || alt) && HudSettings.ShowModifiers)
            {
                text = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + c;
            }
            else if (HudSettings.Chain && !ctrl && !alt)
            {
                chain = true;
                if (repeat)
                    text = _text;
                else if (_visible && _isChain && (now - _lastKeyMs) < HudSettings.HoldMs)
                    text = _text + c;
                else
                    text = c.ToString();

                if (text.Length > HudSettings.ChainMax)
                    text = text.Substring(text.Length - HudSettings.ChainMax);
            }
            else
            {
                text = c.ToString();
            }

            _lastKeyMs = now;
            Trigger(text, chain);
        }

        // Shows the HUD with the given text (also used for the settings preview).
        public static void Flash(string text)
        {
            if (!HudSettings.Enabled) return;
            Trigger(text, false);
        }

        private static void Trigger(string text, bool chain)
        {
            _text = text;
            _isChain = chain;
            _startMs = _clock.ElapsedMilliseconds;
            _visible = true;
            _dirty = true;
            if (!_timer.Enabled) _timer.Start();
        }

        // ---- fade ----
        public static double CurrentAlpha()
        {
            if (!_visible) return 0.0;
            long el = _clock.ElapsedMilliseconds - _startMs;
            if (el <= HudSettings.HoldMs) return 1.0;
            if (HudSettings.FadeMs <= 0) return 0.0;
            double t = (el - HudSettings.HoldMs) / (double)HudSettings.FadeMs;
            if (t >= 1.0) return 0.0;
            t = 1.0 - t;
            return t * t * (3.0 - 2.0 * t); // smoothstep ease
        }

        private static void OnTick(object sender, EventArgs e)
        {
            double a = CurrentAlpha();
            if (a <= 0.0)
            {
                _timer.Stop();
                _visible = false;
                _lastStep = -1;
                RedrawViews();
                return;
            }

            int step = (int)Math.Round(a * Steps);
            if (_dirty || step != _lastStep)
            {
                _dirty = false;
                _lastStep = step;
                RedrawViews();
            }
        }

        private static void RedrawViews()
        {
            RhinoDoc doc = RhinoDoc.ActiveDoc;
            if (doc == null) return;
            RhinoView v = doc.Views.ActiveView;
            if (HudSettings.ActiveViewOnly && v != null)
                v.Redraw();
            else
                doc.Views.Redraw();
        }

        // ---- bitmap cache ----
        public static bool TryGetBitmap(int step, out DisplayBitmap bmp, out Size size)
        {
            bmp = null;
            size = Size.Empty;
            if (step <= 0 || string.IsNullOrEmpty(_text)) return false;

            if (_cacheText != _text || _cacheVersion != HudSettings.Version)
            {
                ClearCache();
                _cacheText = _text;
                _cacheVersion = HudSettings.Version;
            }

            CacheEntry entry;
            if (!_cache.TryGetValue(step, out entry))
            {
                entry = new CacheEntry();
                entry.Bmp = PillRenderer.Render(_text, step / (float)Steps);
                entry.Dbm = new DisplayBitmap(entry.Bmp);
                _cache[step] = entry;
                _cacheSize = entry.Bmp.Size;
            }

            bmp = entry.Dbm;
            size = _cacheSize;
            return true;
        }

        private static void ClearCache()
        {
            foreach (KeyValuePair<int, CacheEntry> kv in _cache)
            {
                object o = kv.Value.Dbm;
                IDisposable d = o as IDisposable;
                if (d != null) d.Dispose();
                if (kv.Value.Bmp != null) kv.Value.Bmp.Dispose();
            }
            _cache.Clear();
            _cacheText = null;
            _cacheVersion = -1;
        }
    }

    // -----------------------------------------------------------------
    //  Display conduit: screen-space overlay, nothing goes in the model
    // -----------------------------------------------------------------
    internal class HudConduit : DisplayConduit
    {
        protected override void DrawForeground(DrawEventArgs e)
        {
            if (!KeyHudEngine.IsVisible) return;

            double a = KeyHudEngine.CurrentAlpha();
            int step = (int)Math.Round(a * KeyHudEngine.Steps);
            if (step <= 0) return;

            if (HudSettings.ActiveViewOnly)
            {
                RhinoView av = e.RhinoDoc.Views.ActiveView;
                if (av == null || av.ActiveViewportID != e.Viewport.Id) return;
            }

            DisplayBitmap bmp;
            Size size;
            if (!KeyHudEngine.TryGetBitmap(step, out bmp, out size)) return;

            Size vp = e.Viewport.Size;
            int m = HudSettings.Margin;
            int x, y;

            switch (HudSettings.Position)
            {
                case 1: x = m; y = vp.Height - size.Height - m; break;                          // BottomLeft
                case 2: x = vp.Width - size.Width - m; y = vp.Height - size.Height - m; break;  // BottomRight
                case 3: x = (vp.Width - size.Width) / 2; y = m; break;                          // TopCenter
                case 4: x = m; y = m; break;                                                    // TopLeft
                case 5: x = vp.Width - size.Width - m; y = m; break;                            // TopRight
                case 6: x = (vp.Width - size.Width) / 2; y = (vp.Height - size.Height) / 2; break; // Center
                default: x = (vp.Width - size.Width) / 2; y = vp.Height - size.Height - m; break;  // BottomCenter
            }

            e.Display.DrawBitmap(bmp, x, y);
        }
    }

    // -----------------------------------------------------------------
    //  GDI+ renderer: anti-aliased rounded pill + border + soft shadow
    // -----------------------------------------------------------------
    internal static class PillRenderer
    {
        public static Bitmap Render(string text, float alpha)
        {
            float fontPx = HudSettings.FontSize;
            string fontName = HudSettings.FontNames[HudSettings.FontIndex];
            int shadow = Math.Max(4, (int)(fontPx * 0.35f));

            using (Font font = new Font(fontName, fontPx, FontStyle.Bold, GraphicsUnit.Pixel))
            using (StringFormat fmt = new StringFormat(StringFormat.GenericTypographic))
            {
                fmt.Alignment = StringAlignment.Center;
                fmt.LineAlignment = StringAlignment.Center;
                fmt.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;

                SizeF ts;
                using (Bitmap probe = new Bitmap(1, 1))
                using (Graphics pg = Graphics.FromImage(probe))
                {
                    pg.TextRenderingHint = TextRenderingHint.AntiAlias;
                    ts = pg.MeasureString(text, font, 4096, fmt);
                }

                float padX = fontPx * 0.60f;
                float padY = fontPx * 0.38f;
                int pillW = (int)Math.Ceiling(ts.Width + padX * 2f);
                int pillH = (int)Math.Ceiling(ts.Height + padY * 2f);
                if (pillW < pillH) pillW = pillH; // single letters get a balanced shape

                int bw = pillW + shadow * 2;
                int bh = pillH + shadow * 2;
                Bitmap bmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);

                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias; // grayscale AA is correct on a transparent surface

                    RectangleF r = new RectangleF(shadow, shadow, pillW, pillH);
                    float radius = pillH * 0.30f;

                    // soft shadow: stacked translucent rounded rects
                    int layerAlpha = (int)(9f * alpha);
                    if (layerAlpha > 0)
                    {
                        for (int i = shadow; i >= 1; i--)
                        {
                            RectangleF sr = new RectangleF(r.X - i, r.Y - i + 1.5f, r.Width + 2 * i, r.Height + 2 * i);
                            using (GraphicsPath sp = RoundRect(sr, radius + i))
                            using (SolidBrush sb = new SolidBrush(Color.FromArgb(layerAlpha, 0, 0, 0)))
                            {
                                g.FillPath(sb, sp);
                            }
                        }
                    }

                    // body: subtle vertical gradient
                    int bgA = (int)(255f * (HudSettings.OpacityPct / 100f) * alpha);
                    using (GraphicsPath body = RoundRect(r, radius))
                    using (LinearGradientBrush lg = new LinearGradientBrush(
                        r, Color.FromArgb(bgA, 40, 43, 50), Color.FromArgb(bgA, 22, 24, 29), 90f))
                    {
                        g.FillPath(lg, body);
                    }

                    // hairline border (half-pixel inset keeps it crisp)
                    RectangleF br = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
                    using (GraphicsPath bp = RoundRect(br, radius))
                    using (Pen pen = new Pen(Color.FromArgb((int)(255f * alpha * 0.22f), 255, 255, 255), 1f))
                    {
                        g.DrawPath(pen, bp);
                    }

                    // text
                    using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(255f * alpha), 245, 246, 248)))
                    {
                        g.DrawString(text, font, tb, r, fmt);
                    }
                }
                return bmp;
            }
        }

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            if (d > r.Height) d = r.Height;
            if (d > r.Width) d = r.Width;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
