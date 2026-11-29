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
using System.Text;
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
            OptionToggle oPersist = new OptionToggle(HudSettings.Persistent, "Fade", "StayUntilNextKey");
            OptionToggle oSpecial = new OptionToggle(HudSettings.SpecialKeys, "Hide", "Show");
            OptionToggle oBg = new OptionToggle(HudSettings.Background, "Off", "On");
            OptionToggle oGlow = new OptionToggle(HudSettings.Glow, "Off", "On");
            OptionInteger oSize = new OptionInteger(HudSettings.FontSize, 10, 120);
            OptionInteger oHold = new OptionInteger(HudSettings.HoldMs, 100, 10000);
            OptionInteger oFade = new OptionInteger(HudSettings.FadeMs, 0, 5000);
            OptionInteger oOpacity = new OptionInteger(HudSettings.OpacityPct, 10, 100);
            OptionInteger oMarginX = new OptionInteger(HudSettings.MarginX, 0, 2000);
            OptionInteger oMarginY = new OptionInteger(HudSettings.MarginY, 0, 2000);
            OptionInteger oChainMax = new OptionInteger(HudSettings.ChainMax, 1, 24);

            GetOption go = new GetOption();
            go.SetCommandPrompt("KeyHud settings (Enter to finish)");
            go.AcceptNothing(true);

            go.AddOptionToggle("Enabled", ref oEnabled);
            int posIdx = go.AddOptionList("Position", HudSettings.PositionNames, HudSettings.Position);
            int fontIdx = go.AddOptionList("Font", HudSettings.FontOptionNames, HudSettings.FontIndex);
            int colorIdx = go.AddOptionList("Color", HudSettings.ColorOptionNames, HudSettings.ColorIndex);
            go.AddOptionInteger("Size", ref oSize);
            go.AddOptionToggle("Glow", ref oGlow);
            go.AddOptionToggle("Background", ref oBg);
            go.AddOptionInteger("OpacityPercent", ref oOpacity);
            go.AddOptionInteger("MarginX", ref oMarginX);
            go.AddOptionInteger("MarginY", ref oMarginY);
            go.AddOptionInteger("HoldMs", ref oHold);
            go.AddOptionInteger("FadeMs", ref oFade);
            go.AddOptionToggle("Persistent", ref oPersist);
            go.AddOptionToggle("Views", ref oActive);
            go.AddOptionToggle("Modifiers", ref oMods);
            go.AddOptionToggle("SpecialKeys", ref oSpecial);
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
                else if (idx == colorIdx)
                    HudSettings.ColorIndex = go.Option().CurrentListOptionIndex;

                HudSettings.Enabled = oEnabled.CurrentValue;
                HudSettings.ActiveViewOnly = oActive.CurrentValue;
                HudSettings.ShowModifiers = oMods.CurrentValue;
                HudSettings.Chain = oChain.CurrentValue;
                HudSettings.Persistent = oPersist.CurrentValue;
                HudSettings.SpecialKeys = oSpecial.CurrentValue;
                HudSettings.Background = oBg.CurrentValue;
                HudSettings.Glow = oGlow.CurrentValue;
                HudSettings.FontSize = oSize.CurrentValue;
                HudSettings.HoldMs = oHold.CurrentValue;
                HudSettings.FadeMs = oFade.CurrentValue;
                HudSettings.OpacityPct = oOpacity.CurrentValue;
                HudSettings.MarginX = oMarginX.CurrentValue;
                HudSettings.MarginY = oMarginY.CurrentValue;
                HudSettings.ChainMax = oChainMax.CurrentValue;
                HudSettings.Version++;

                KeyHudEngine.Apply();
                KeyHudEngine.Flash("Aa1!"); // live preview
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
        public static bool Persistent = false;   // true = stays until the next key (no fade)
        public static bool SpecialKeys = true;   // Space, Enter, Esc, arrows, F1..F12 ...
        public static bool Background = false;   // pill behind the text (off = text only)
        public static bool Glow = true;          // soft cute glow around the letters
        public static int ColorIndex = 0;        // index into TextColors / GlowColors
        public static int Position = 2;          // index into PositionNames (2 = BottomRight)
        public static int FontIndex = 0;         // index into FontNames
        public static int FontSize = 26;         // pixels
        public static int HoldMs = 700;          // fully visible time
        public static int FadeMs = 450;          // fade-out time
        public static int MarginX = 12;          // distance from left/right edge, px
        public static int MarginY = 22;          // distance from top/bottom edge, px
        public static int OpacityPct = 50;       // overall HUD opacity
        public static int ChainMax = 8;          // max chars when Chain is on
        public static int Version = 0;           // bumped on change -> bitmap cache rebuild

        public static readonly string[] PositionNames = new string[]
        {
            "BottomCenter", "BottomLeft", "BottomRight",
            "TopCenter", "TopLeft", "TopRight", "Center"
        };

        public static readonly string[] FontNames = new string[]
        {
            "Segoe UI", "Consolas", "Calibri", "Arial", "Khmer UI", "Comic Sans MS"
        };

        public static readonly string[] FontOptionNames = new string[]
        {
            "SegoeUI", "Consolas", "Calibri", "Arial", "KhmerUI", "ComicSans"
        };

        public static readonly string[] ColorOptionNames = new string[]
        {
            "Cyan", "Blue", "Green", "Orange", "White"
        };

        public static readonly Color[] TextColors = new Color[]
        {
            Color.FromArgb(190, 245, 255), Color.FromArgb(200, 222, 255),
            Color.FromArgb(200, 255, 215), Color.FromArgb(255, 226, 190),
            Color.FromArgb(255, 255, 255)
        };

        public static readonly Color[] GlowColors = new Color[]
        {
            Color.FromArgb(0, 200, 255), Color.FromArgb(40, 110, 255),
            Color.FromArgb(40, 220, 110), Color.FromArgb(255, 140, 30),
            Color.FromArgb(120, 170, 255)
        };

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        // NOTE: Position / margins / opacity use new "V2" keys so values saved by
        // the first build do not override the new defaults.
        public static void Load()
        {
            PersistentSettings s = KeyHudPlugIn.Instance.Settings;
            Enabled = s.GetBool("Enabled", Enabled);
            ActiveViewOnly = s.GetBool("ActiveViewOnly", ActiveViewOnly);
            ShowModifiers = s.GetBool("ShowModifiers", ShowModifiers);
            Chain = s.GetBool("Chain", Chain);
            Persistent = s.GetBool("Persistent", Persistent);
            SpecialKeys = s.GetBool("SpecialKeys", SpecialKeys);
            Background = s.GetBool("BackgroundV2", Background);
            Glow = s.GetBool("GlowV2", Glow);
            ColorIndex = Clamp(s.GetInteger("ColorIndexV3", ColorIndex), 0, TextColors.Length - 1);
            Position = Clamp(s.GetInteger("PositionV2", Position), 0, PositionNames.Length - 1);
            FontIndex = Clamp(s.GetInteger("FontIndex", FontIndex), 0, FontNames.Length - 1);
            FontSize = Clamp(s.GetInteger("FontSizeV2", FontSize), 10, 120);
            HoldMs = Clamp(s.GetInteger("HoldMs", HoldMs), 100, 10000);
            FadeMs = Clamp(s.GetInteger("FadeMs", FadeMs), 0, 5000);
            MarginX = Clamp(s.GetInteger("MarginXV2", MarginX), 0, 2000);
            MarginY = Clamp(s.GetInteger("MarginYV2", MarginY), 0, 2000);
            OpacityPct = Clamp(s.GetInteger("OpacityV2", OpacityPct), 10, 100);
            ChainMax = Clamp(s.GetInteger("ChainMax", ChainMax), 1, 24);
        }

        public static void Save()
        {
            PersistentSettings s = KeyHudPlugIn.Instance.Settings;
            s.SetBool("Enabled", Enabled);
            s.SetBool("ActiveViewOnly", ActiveViewOnly);
            s.SetBool("ShowModifiers", ShowModifiers);
            s.SetBool("Chain", Chain);
            s.SetBool("Persistent", Persistent);
            s.SetBool("SpecialKeys", SpecialKeys);
            s.SetBool("BackgroundV2", Background);
            s.SetBool("GlowV2", Glow);
            s.SetInteger("ColorIndexV3", ColorIndex);
            s.SetInteger("PositionV2", Position);
            s.SetInteger("FontIndex", FontIndex);
            s.SetInteger("FontSizeV2", FontSize);
            s.SetInteger("HoldMs", HoldMs);
            s.SetInteger("FadeMs", FadeMs);
            s.SetInteger("MarginXV2", MarginX);
            s.SetInteger("MarginYV2", MarginY);
            s.SetInteger("OpacityV2", OpacityPct);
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

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetKeyboardState(byte[] lpKeyState);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
            [Out, MarshalAs(UnmanagedType.LPWStr, SizeConst = 8)] StringBuilder pwszBuff,
            int cchBuff, uint wFlags, IntPtr dwhkl);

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
                        string label = KeyLabel(vk, l);
                        if (label != null)
                            OnKey(label, repeat);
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

        // Converts a virtual key into the text to show: real characters from the
        // active keyboard layout (letters, digits, symbols, Khmer ...) or a
        // name for special keys. Returns null for keys we ignore.
        private static string KeyLabel(int vk, uint lParam)
        {
            // pure modifier / lock keys: ignore
            if (vk == 0x10 || vk == 0x11 || vk == 0x12 || (vk >= 0xA0 && vk <= 0xA5) ||
                vk == 0x5B || vk == 0x5C || vk == 0x14 || vk == 0x90 || vk == 0x91)
                return null;

            // named keys
            string name = null;
            switch (vk)
            {
                case 0x20: name = "Space"; break;
                case 0x0D: name = "Enter"; break;
                case 0x08: name = "Backspace"; break;
                case 0x09: name = "Tab"; break;
                case 0x1B: name = "Esc"; break;
                case 0x2E: name = "Del"; break;
                case 0x2D: name = "Ins"; break;
                case 0x24: name = "Home"; break;
                case 0x23: name = "End"; break;
                case 0x21: name = "PgUp"; break;
                case 0x22: name = "PgDn"; break;
                case 0x25: name = "\u2190"; break; // left arrow
                case 0x26: name = "\u2191"; break; // up arrow
                case 0x27: name = "\u2192"; break; // right arrow
                case 0x28: name = "\u2193"; break; // down arrow
            }
            if (vk >= 0x70 && vk <= 0x7B) name = "F" + (vk - 0x6F).ToString();
            if (name != null)
                return HudSettings.SpecialKeys ? name : null;

            // printable characters via the current keyboard layout
            byte[] ks = new byte[256];
            if (!GetKeyboardState(ks)) return null;
            // remove Ctrl/Alt so Ctrl+A does not become a control character
            ks[0x11] = 0; ks[0x12] = 0; ks[0xA2] = 0; ks[0xA3] = 0; ks[0xA4] = 0; ks[0xA5] = 0;

            StringBuilder sb = new StringBuilder(8);
            uint scan = (lParam >> 16) & 0xFF;
            int n = ToUnicodeEx((uint)vk, scan, ks, sb, 8, 4, GetKeyboardLayout(0));
            if (n <= 0) return null; // dead key or no character
            string res = sb.ToString(0, n);
            if (res.Length == 1 && char.IsControl(res[0])) return null;
            return res;
        }

        private static void OnKey(string c, bool repeat)
        {
            bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
            bool alt = (GetKeyState(0x12) & 0x8000) != 0;
            bool shift = (GetKeyState(0x10) & 0x8000) != 0;
            long now = _clock.ElapsedMilliseconds;
            string text;
            bool chain = false;
            if ((ctrl || alt) && c.Length == 1) c = c.ToUpperInvariant();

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
                    text = c;

                if (text.Length > HudSettings.ChainMax)
                    text = text.Substring(text.Length - HudSettings.ChainMax);
            }
            else
            {
                text = c;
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
            if (HudSettings.Persistent) return 1.0;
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
            if (HudSettings.Persistent && _visible)
            {
                if (_dirty)
                {
                    _dirty = false;
                    RedrawViews();
                }
                return;
            }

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
            int pad = PillRenderer.Pad();
            int cw = size.Width - 2 * pad;    // content (text) box, without glow padding
            int ch = size.Height - 2 * pad;
            int mx = HudSettings.MarginX;
            int my = HudSettings.MarginY;
            int cx, cy;

            switch (HudSettings.Position)
            {
                case 1: cx = mx; cy = vp.Height - ch - my; break;                       // BottomLeft
                case 2: cx = vp.Width - cw - mx; cy = vp.Height - ch - my; break;       // BottomRight
                case 3: cx = (vp.Width - cw) / 2; cy = my; break;                       // TopCenter
                case 4: cx = mx; cy = my; break;                                        // TopLeft
                case 5: cx = vp.Width - cw - mx; cy = my; break;                        // TopRight
                case 6: cx = (vp.Width - cw) / 2; cy = (vp.Height - ch) / 2; break;     // Center
                default: cx = (vp.Width - cw) / 2; cy = vp.Height - ch - my; break;     // BottomCenter
            }

            int x = cx - pad;
            int y = cy - pad;

            e.Display.DrawBitmap(bmp, x, y);
        }
    }

    // -----------------------------------------------------------------
    //  GDI+ renderer: crisp text + soft glow (+ optional pill background)
    // -----------------------------------------------------------------
    internal static class PillRenderer
    {
        // transparent padding around the text so the glow / shadow is not clipped
        public static int Pad()
        {
            return Math.Max(6, (int)(HudSettings.FontSize * 0.6f));
        }

        private static Font MakeFont(string name, float px)
        {
            try
            {
                return new Font(name, px, FontStyle.Bold, GraphicsUnit.Pixel);
            }
            catch (ArgumentException)
            {
                return new Font(name, px, FontStyle.Regular, GraphicsUnit.Pixel);
            }
        }

        public static Bitmap Render(string text, float alpha)
        {
            float fontPx = HudSettings.FontSize;
            string fontName = HudSettings.FontNames[HudSettings.FontIndex];
            int pad = Pad();
            float a = alpha * (HudSettings.OpacityPct / 100f);
            Color textColor = HudSettings.TextColors[HudSettings.ColorIndex];
            Color glowColor = HudSettings.GlowColors[HudSettings.ColorIndex];

            using (Font font = MakeFont(fontName, fontPx))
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

                float padX = 0f, padY = 0f;
                if (HudSettings.Background)
                {
                    padX = fontPx * 0.60f;
                    padY = fontPx * 0.38f;
                }

                int cw = (int)Math.Ceiling(ts.Width + padX * 2f);
                int ch = (int)Math.Ceiling(ts.Height + padY * 2f);
                if (HudSettings.Background && cw < ch) cw = ch;

                int bw = cw + pad * 2;
                int bh = ch + pad * 2;
                Bitmap bmp = new Bitmap(bw, bh, PixelFormat.Format32bppArgb);

                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAlias; // grayscale AA is correct on a transparent surface

                    RectangleF r = new RectangleF(pad, pad, cw, ch);

                    if (HudSettings.Background)
                        DrawPill(g, r, pad, a);

                    if (HudSettings.Glow)
                        DrawGlow(g, text, font, r, fmt, glowColor, a, bw, bh);

                    // very light dark shadow keeps text readable on bright backgrounds
                    RectangleF sr = new RectangleF(r.X + 0.8f, r.Y + 1.2f, r.Width, r.Height);
                    using (SolidBrush sb = new SolidBrush(Color.FromArgb((int)(255f * a * 0.30f), 0, 0, 0)))
                    {
                        g.DrawString(text, font, sb, sr, fmt);
                    }

                    // main letters
                    using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(255f * a), textColor)))
                    {
                        g.DrawString(text, font, tb, r, fmt);
                    }
                }
                return bmp;
            }
        }

        // Glow: draw the letters (thick outline + fill) on a 1/4-size bitmap, then
        // stretch it back up with bicubic interpolation = cheap, soft blur.
        private static void DrawGlow(Graphics g, string text, Font font, RectangleF r,
            StringFormat fmt, Color glow, float a, int bw, int bh)
        {
            const float k = 0.25f;
            int sw = Math.Max(2, (int)Math.Ceiling(bw * k));
            int sh = Math.Max(2, (int)Math.Ceiling(bh * k));

            using (Bitmap small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
            {
                using (Graphics sg = Graphics.FromImage(small))
                using (GraphicsPath gp = new GraphicsPath())
                {
                    sg.Clear(Color.Transparent);
                    sg.SmoothingMode = SmoothingMode.AntiAlias;
                    RectangleF sr = new RectangleF(r.X * k, r.Y * k, r.Width * k, r.Height * k);
                    gp.AddString(text, font.FontFamily, (int)font.Style, font.Size * k, sr, fmt);
                    using (Pen pen = new Pen(Color.FromArgb(170, glow), 2.6f))
                    using (SolidBrush fb = new SolidBrush(Color.FromArgb(255, glow)))
                    {
                        pen.LineJoin = LineJoin.Round;
                        sg.DrawPath(pen, gp);
                        sg.FillPath(fb, gp);
                    }
                }

                ColorMatrix cm = new ColorMatrix();
                cm.Matrix33 = Math.Min(1f, a * 0.85f);
                using (ImageAttributes ia = new ImageAttributes())
                {
                    ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    ia.SetWrapMode(WrapMode.TileFlipXY);

                    InterpolationMode oldMode = g.InterpolationMode;
                    PixelOffsetMode oldPix = g.PixelOffsetMode;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    Rectangle dest = new Rectangle(0, 0, bw, bh);
                    for (int pass = 0; pass < 2; pass++) // two passes = stronger glow
                        g.DrawImage(small, dest, 0, 0, sw, sh, GraphicsUnit.Pixel, ia);
                    g.InterpolationMode = oldMode;
                    g.PixelOffsetMode = oldPix;
                }
            }
        }

        // Optional pill (Background = On): soft shadow + gradient body + hairline border
        private static void DrawPill(Graphics g, RectangleF r, int shadow, float a)
        {
            float radius = r.Height * 0.30f;

            int layerAlpha = (int)(9f * a);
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

            int bgA = (int)(255f * a);
            using (GraphicsPath body = RoundRect(r, radius))
            using (LinearGradientBrush lg = new LinearGradientBrush(
                r, Color.FromArgb(bgA, 40, 43, 50), Color.FromArgb(bgA, 22, 24, 29), 90f))
            {
                g.FillPath(lg, body);
            }

            RectangleF br = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
            using (GraphicsPath bp = RoundRect(br, radius))
            using (Pen pen = new Pen(Color.FromArgb((int)(255f * a * 0.22f), 255, 255, 255), 1f))
            {
                g.DrawPath(pen, bp);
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
