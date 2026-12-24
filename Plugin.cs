#pragma warning disable CA1416
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BepInEx.Unity.IL2CPP.Utils.Collections;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Unity.Cinemachine;
using EHS;
using EHS.Player;

namespace PhotoModeMod
{
    public enum MenuCorner { TopLeft, TopRight, BottomLeft, BottomRight }

    // This game renders IMGUI in linear colour space, which darkens every mid-tone colour
    // (white stays white). Raising colours to 1/2.2 before drawing cancels that out.
    internal static class Ui
    {
        private const float Gamma = 1f / 2.2f;

        internal static Color Fix(Color c)
        {
            if (!Plugin.CorrectColors.Value) return c;
            return new Color(Mathf.Pow(c.r, Gamma), Mathf.Pow(c.g, Gamma), Mathf.Pow(c.b, Gamma), c.a);
        }

        private static string FixHex(string hex)
        {
            if (!Plugin.CorrectColors.Value) return hex;
            string o = "";
            for (int i = 0; i < 6; i += 2)
            {
                float v = Convert.ToInt32(hex.Substring(i, 2), 16) / 255f;
                int b = Mathf.RoundToInt(Mathf.Pow(v, Gamma) * 255f);
                o += (b < 0 ? 0 : b > 255 ? 255 : b).ToString("X2");
            }
            return o;
        }

        // Corrects every <color=#RRGGBB> tag inside a rich-text string.
        internal static string FixRich(string s)
        {
            if (!Plugin.CorrectColors.Value) return s;

            const string tag = "<color=#";
            var sb = new System.Text.StringBuilder(s.Length);
            int i = 0;
            while (i < s.Length)
            {
                int at = s.IndexOf(tag, i, StringComparison.Ordinal);
                if (at < 0 || at + tag.Length + 6 > s.Length)
                {
                    sb.Append(s, i, s.Length - i);
                    break;
                }

                sb.Append(s, i, at - i + tag.Length);
                sb.Append(FixHex(s.Substring(at + tag.Length, 6)));
                i = at + tag.Length + 6;
            }
            return sb.ToString();
        }
    }

    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "local.fih.photomode";
        public const string PluginName = "Photo Mode";
        public const string PluginVersion = "1.6.0";

        internal static ManualLogSource Logger;
        private PhotoModeBehaviour behaviour;

        internal static ConfigEntry<KeyCode> KeyScreenshot, KeyHud, KeyFreeze, KeyPostFx, KeyCleanCapture, KeyMenu;
        internal static ConfigEntry<KeyCode> KeyFreeCam, KeyFovUp, KeyFovDown, KeyFovReset, KeyGrid;
        internal static ConfigEntry<bool> ShutterFlash;
        internal static ConfigEntry<MenuCorner> Corner;
        internal static ConfigEntry<int> FontSize, SuperSize;
        internal static ConfigEntry<float> MenuScale, MenuOpacity;
        internal static ConfigEntry<bool> CorrectColors;
        internal static ConfigEntry<bool> ShowMenuOnStart, HideWorldSpaceUi, RescanWhileHidden, AskWhereToSave;
        internal static ConfigEntry<string> LastFolder;
        internal static ConfigEntry<string> KeepCanvasNames;
        internal static ConfigEntry<float> FreeCamSpeed, FreeCamFast, FreeCamSlow, LookSensitivity;
        internal static ConfigEntry<float> FovSpeed, FovWheelStep, FovMin, FovMax;

        public override void Load()
        {
            Logger = Log;

            KeyScreenshot   = Config.Bind("Keys", "Screenshot",   KeyCode.F1, "Save a screenshot (menu hidden for that frame) to BepInEx/screenshots.");
            KeyHud          = Config.Bind("Keys", "HideHud",      KeyCode.F2, "Hide or show the game's UI.");
            KeyFreeze       = Config.Bind("Keys", "FreezeTime",   KeyCode.F3, "Freeze or resume time. Only works when no other players are in the session.");
            KeyPostFx       = Config.Bind("Keys", "PostProcessing", KeyCode.F4, "Turn post-processing volumes off or on.");
            KeyCleanCapture = Config.Bind("Keys", "CleanCapture", KeyCode.F5, "Toggle the game's own clean-capture camera mode.");
            KeyMenu         = Config.Bind("Keys", "ToggleMenu",   KeyCode.F6, "Show or hide this keybind menu.");
            KeyFreeCam      = Config.Bind("Keys", "FreeCamera",   KeyCode.Home, "Toggle the free fly camera (player controls are blocked while it is on).");
            KeyFovUp        = Config.Bind("Keys", "FovWider",     KeyCode.PageUp, "Hold to widen the field of view.");
            KeyFovDown      = Config.Bind("Keys", "FovNarrower",  KeyCode.PageDown, "Hold to narrow the field of view (zoom in).");
            KeyGrid         = Config.Bind("Keys", "CompositionGrid", KeyCode.Backslash, "Show or hide a rule-of-thirds grid (never included in screenshots).");
            KeyFovReset     = Config.Bind("Keys", "FovReset",     KeyCode.End, "Give the field of view back to the game.");

            Corner          = Config.Bind("Menu", "Corner", MenuCorner.TopLeft, "Screen corner for the menu: TopLeft, TopRight, BottomLeft, BottomRight.");
            FontSize        = Config.Bind("Menu", "FontSize", 14, "Menu text size.");
            ShowMenuOnStart = Config.Bind("Menu", "ShowOnStart", true, "Show the menu when the game starts.");
            MenuScale       = Config.Bind("Menu", "Scale", 1f, "Menu size multiplier (1 = default, 1.5 = bigger).");
            MenuOpacity     = Config.Bind("Menu", "Opacity", 0.85f, "Menu background opacity (0 to 1).");
            CorrectColors   = Config.Bind("Menu", "CorrectColors", true, "Brightens menu colours to cancel the game's linear colour space. Turn off if the menu looks washed out.");

            AskWhereToSave  = Config.Bind("Screenshot", "AskWhereToSave", true, "Open a Save As window for every screenshot. When off, screenshots go straight to BepInEx/screenshots.");
            ShutterFlash    = Config.Bind("Screenshot", "ShutterFlash", true, "Brief white flash after a screenshot is taken (not part of the saved image).");
            LastFolder      = Config.Bind("Screenshot", "LastFolder", "", "The folder the Save As window opens in. Updated automatically.");
            SuperSize       = Config.Bind("Screenshot", "SuperSize", 1, "Resolution multiplier for screenshots (1 = screen size, 2 = double, ...).");

            HideWorldSpaceUi = Config.Bind("Hud", "HideWorldSpaceUi", false, "Also hide world-space canvases (name tags, in-world UI).");
            RescanWhileHidden = Config.Bind("Hud", "RescanWhileHidden", false, "Keep hiding UI that appears while the HUD is hidden. This also hides the pause menu.");
            KeepCanvasNames = Config.Bind("Hud", "KeepCanvasNames", "Explorer,UniverseLib",
                "Comma-separated name fragments; canvases whose name (or root name) contains one are never hidden.");

            FreeCamSpeed    = Config.Bind("FreeCamera", "Speed", 6f, "Free camera speed in units per second.");
            FreeCamFast     = Config.Bind("FreeCamera", "FastMultiplier", 4f, "Speed multiplier while holding Left Shift.");
            FreeCamSlow     = Config.Bind("FreeCamera", "SlowMultiplier", 0.25f, "Speed multiplier while holding Left Alt.");
            LookSensitivity = Config.Bind("FreeCamera", "LookSensitivity", 2f, "Mouse look sensitivity.");

            FovSpeed        = Config.Bind("Fov", "ChangeSpeed", 30f, "Degrees per second while a FOV key is held.");
            FovWheelStep    = Config.Bind("Fov", "WheelStep", 3f, "Degrees per mouse wheel notch while the free camera is on.");
            FovMin          = Config.Bind("Fov", "Min", 10f, "Smallest allowed field of view.");
            FovMax          = Config.Bind("Fov", "Max", 120f, "Largest allowed field of view.");

            PhotoState.MenuVisible = ShowMenuOnStart.Value;

            try
            {
                ClassInjector.RegisterTypeInIl2Cpp<PhotoModeBehaviour>();
                behaviour = AddComponent<PhotoModeBehaviour>();
            }
            catch (Exception e)
            {
                Logger.LogError("Could not register the Photo Mode component: " + e);
                return;
            }

            Logger.LogInfo($"{PluginName} {PluginVersion} loaded. Screenshots go to {PhotoState.ScreenshotDir}");
        }

        public override bool Unload()
        {
            if (behaviour != null)
            {
                behaviour.enabled = false;
                behaviour.StopAllCoroutines();
                UnityEngine.Object.Destroy(behaviour);
                behaviour = null;
            }
            PhotoState.RestoreForUnload();
            return true;
        }
    }

    public class PhotoModeBehaviour : MonoBehaviour
    {
        private struct Row { public bool IsGroup; public string Key, Name, Status; }

        private static readonly Color Accent = new Color(0.31f, 0.76f, 0.97f, 1f);
        private static readonly Color KeyColor = new Color(1f, 0.82f, 0.40f, 1f);
        private static readonly Color Dim = new Color(0.68f, 0.72f, 0.79f, 1f);

        private bool drawFailed;
        private int lateErrors;
        private int styleFs = -1;
        private GUIStyle keyStyle, nameStyle, statusStyle, titleStyle, hintStyle, groupStyle, noteStyle;

        private readonly List<Row> rows = new List<Row>();
        private readonly List<string> notes = new List<string>();
        private float nextRebuild;

        public PhotoModeBehaviour(IntPtr ptr) : base(ptr) { }

        private void Update()
        {
            try
            {
                PhotoState.RunQueued();

                if (PhotoState.Instance == null)
                {
                    PhotoState.Instance = this;
                    Plugin.Logger.LogInfo("Photo Mode component is running.");
                }

                // This component is the "source" the game's movement-block list remembers.
                if (PhotoState.BlockSource == null) PhotoState.BlockSource = this;

                if (!PhotoState.InputBroken)
                {
                    if (PhotoState.Down(Plugin.KeyMenu.Value)) PhotoState.MenuVisible = !PhotoState.MenuVisible;
                    if (PhotoState.Down(Plugin.KeyScreenshot.Value)) PhotoState.TakeScreenshot();
                    if (PhotoState.Down(Plugin.KeyHud.Value)) PhotoState.ToggleHud();
                    if (PhotoState.Down(Plugin.KeyFreeze.Value)) PhotoState.ToggleFreeze();
                    if (PhotoState.Down(Plugin.KeyPostFx.Value)) PhotoState.TogglePostFx();
                    if (PhotoState.Down(Plugin.KeyCleanCapture.Value)) PhotoState.ToggleCleanCapture();
                    if (PhotoState.Down(Plugin.KeyFreeCam.Value)) PhotoState.ToggleFreeCam();
                    if (PhotoState.Down(Plugin.KeyGrid.Value)) PhotoState.ToggleGrid();
                }
                PhotoState.Tick();
            }
            catch (Exception e) { Plugin.Logger.LogError(e); }
        }

        private void LateUpdate()
        {
            try
            {
                // The game recomputes Time.timeScale itself, so re-apply the freeze every frame.
                if (PhotoState.Frozen) Time.timeScale = 0f;

                // After the game's camera code has run, so these values win for rendering.
                PhotoState.FreeCamUpdate();
                PhotoState.FovUpdate();
            }
            catch (Exception e)
            {
                if (++lateErrors <= 3) Plugin.Logger.LogError(e);
            }
        }

        private void OnGUI()
        {
            if (drawFailed) return;
            if (Time.frameCount == PhotoState.SuppressMenuFrame) return; // keep every overlay out of screenshots

            // IMGUI sends several events per frame; only the repaint needs drawing.
            var ev = Event.current;
            if (ev == null || ev.type != EventType.Repaint) return;

            try
            {
                if (PhotoState.GridOn) DrawGrid();
                if (PhotoState.MenuVisible) Draw();
                DrawFlash();
            }
            catch (Exception e)
            {
                drawFailed = true;
                Plugin.Logger.LogError("Overlay drawing failed, overlays disabled: " + e);
            }
        }

        private static void DrawGrid()
        {
            float w = Screen.width, h = Screen.height;
            var line = new Color(1f, 1f, 1f, 0.40f);
            Fill(w / 3f, 0f, 1.5f, h, line);
            Fill(w * 2f / 3f, 0f, 1.5f, h, line);
            Fill(0f, h / 3f, w, 1.5f, line);
            Fill(0f, h * 2f / 3f, w, 1.5f, line);
        }

        private static void DrawFlash()
        {
            float a = PhotoState.FlashAlpha();
            if (a > 0f) Fill(0f, 0f, Screen.width, Screen.height, new Color(1f, 1f, 1f, a));
        }

        private static GUIStyle MakeStyle(int size, TextAnchor anchor, Color color, bool bold, bool rich)
        {
            var st = new GUIStyle
            {
                fontSize = size,
                richText = rich,
                wordWrap = false,
                alignment = anchor,
                fontStyle = bold ? FontStyle.Bold : FontStyle.Normal
            };
            st.normal.textColor = Ui.Fix(color);
            return st;
        }

        private void EnsureStyles(int fs)
        {
            if (keyStyle != null && styleFs == fs) return;
            styleFs = fs;

            keyStyle    = MakeStyle(fs - 1, TextAnchor.MiddleCenter, KeyColor, true, false);
            nameStyle   = MakeStyle(fs, TextAnchor.MiddleLeft, Color.white, false, false);
            statusStyle = MakeStyle(fs, TextAnchor.MiddleRight, Color.white, true, true);
            titleStyle  = MakeStyle(fs + 3, TextAnchor.MiddleLeft, Accent, true, false);
            hintStyle   = MakeStyle(fs - 2, TextAnchor.MiddleRight, Dim, false, false);
            groupStyle  = MakeStyle(fs - 3, TextAnchor.MiddleLeft, Dim, true, false);
            noteStyle   = MakeStyle(fs - 1, TextAnchor.MiddleLeft, Color.white, false, true);
        }

        private static void Fill(float x, float y, float w, float h, Color c)
        {
            GUI.color = Ui.Fix(c);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = Color.white;
        }

        private static string Short(KeyCode k)
        {
            switch (k)
            {
                case KeyCode.PageUp: return "PgUp";
                case KeyCode.PageDown: return "PgDn";
                case KeyCode.Backslash: return "\\";
                case KeyCode.LeftBracket: return "[";
                case KeyCode.RightBracket: return "]";
                case KeyCode.Alpha0: return "0";
                case KeyCode.Alpha1: return "1";
                case KeyCode.Alpha2: return "2";
                case KeyCode.Alpha3: return "3";
                case KeyCode.Alpha4: return "4";
                case KeyCode.Alpha5: return "5";
                case KeyCode.Alpha6: return "6";
                case KeyCode.Alpha7: return "7";
                case KeyCode.Alpha8: return "8";
                case KeyCode.Alpha9: return "9";
                default: return k.ToString();
            }
        }

        private static string OnOff(bool on) =>
            on ? "<color=#7CFC7C>ON</color>" : "<color=#8C95A3>OFF</color>";

        private void Group(string name) => rows.Add(new Row { IsGroup = true, Name = name });
        private void Item(string key, string name, string status) =>
            rows.Add(new Row { Key = key, Name = name, Status = Ui.FixRich(status) });

        // Strings are rebuilt a few times per second, not on every repaint.
        private void Rebuild()
        {
            rows.Clear();
            notes.Clear();

            Group("CAPTURE");
            Item(Short(Plugin.KeyScreenshot.Value), "Screenshot", PhotoState.ScreenshotStatus());
            Item(Short(Plugin.KeyCleanCapture.Value), "Clean capture (game)", OnOff(PhotoState.CleanCaptureOn()));

            Group("CAMERA");
            Item(Short(Plugin.KeyFreeCam.Value), "Free camera", OnOff(PhotoState.FreeCam));
            Item(Short(Plugin.KeyFovUp.Value) + "/" + Short(Plugin.KeyFovDown.Value),
                 "Field of view (" + Short(Plugin.KeyFovReset.Value) + " = reset)", PhotoState.FovStatus());
            Item(Short(Plugin.KeyGrid.Value), "Composition grid", OnOff(PhotoState.GridOn));

            Group("SCENE");
            Item(Short(Plugin.KeyHud.Value), "Hide HUD", OnOff(PhotoState.HudHidden));
            Item(Short(Plugin.KeyFreeze.Value), "Freeze time", PhotoState.FreezeStatus());
            Item(Short(Plugin.KeyPostFx.Value), "Post-processing off", OnOff(PhotoState.PostFxOff));

            if (PhotoState.FreeCam)
            {
                notes.Add(Ui.FixRich("<color=#8C95A3>WASD move   |   Space / Ctrl up / down</color>"));
                notes.Add(Ui.FixRich("<color=#8C95A3>Shift fast   |   Alt slow   |   Wheel = FOV</color>"));
            }
            string toast = PhotoState.ActiveToast();
            if (toast != null) notes.Add(Ui.FixRich("<color=#FFB347>" + toast + "</color>"));
            if (PhotoState.InputBroken) notes.Add(Ui.FixRich("<color=#FF7070>Key input unavailable</color>"));
        }

        private void Draw()
        {
            float scale = Mathf.Max(0.5f, Plugin.MenuScale.Value);
            int fs = Mathf.Max(9, Mathf.RoundToInt(Plugin.FontSize.Value * scale));
            EnsureStyles(fs);

            float now = Time.realtimeSinceStartup;
            if (rows.Count == 0 || now >= nextRebuild)
            {
                Rebuild();
                nextRebuild = now + 0.15f;
            }

            float pad = fs * 0.9f, rowH = fs * 1.7f, groupH = fs * 1.5f, titleH = fs * 2.2f;
            float keyW = fs * 7.2f, capW = fs * 6.5f, width = fs * 28f, noteH = fs * 1.5f, margin = fs * 0.9f, accentH = 3f;

            int groups = 0, items = 0;
            for (int i = 0; i < rows.Count; i++) { if (rows[i].IsGroup) groups++; else items++; }

            float height = accentH + titleH + groups * groupH + items * rowH + pad * 0.7f;
            if (notes.Count > 0) height += pad * 0.5f + notes.Count * noteH;

            bool leftSide = Plugin.Corner.Value == MenuCorner.TopLeft || Plugin.Corner.Value == MenuCorner.BottomLeft;
            bool topSide = Plugin.Corner.Value == MenuCorner.TopLeft || Plugin.Corner.Value == MenuCorner.TopRight;
            float x = leftSide ? margin : Screen.width - width - margin;
            float y = topSide ? margin : Screen.height - height - margin;

            Fill(x - 1f, y - 1f, width + 2f, height + 2f, new Color(1f, 1f, 1f, 0.14f));                    // border
            Fill(x, y, width, height, new Color(0.07f, 0.08f, 0.10f, Mathf.Clamp01(Plugin.MenuOpacity.Value))); // panel
            Fill(x, y, width, accentH, Accent);                                                              // accent bar

            float inner = width - pad * 2f;
            float cy = y + accentH;

            GUI.Label(new Rect(x + pad, cy, inner, titleH), "PHOTO MODE", titleStyle);
            GUI.Label(new Rect(x + pad, cy, inner, titleH), Short(Plugin.KeyMenu.Value) + " hides this menu", hintStyle);
            cy += titleH;
            Fill(x + pad, cy - 1f, inner, 1f, new Color(1f, 1f, 1f, 0.10f));

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.IsGroup)
                {
                    GUI.Label(new Rect(x + pad, cy, inner, groupH), r.Name, groupStyle);
                    cy += groupH;
                    continue;
                }

                // keycap
                Fill(x + pad, cy + rowH * 0.16f, capW, rowH * 0.68f, new Color(1f, 1f, 1f, 0.09f));
                GUI.Label(new Rect(x + pad, cy, capW, rowH), r.Key, keyStyle);

                GUI.Label(new Rect(x + pad + keyW, cy, inner - keyW, rowH), r.Name, nameStyle);
                GUI.Label(new Rect(x + pad, cy, inner, rowH), r.Status, statusStyle);
                cy += rowH;
            }

            if (notes.Count > 0)
            {
                cy += pad * 0.5f;
                for (int i = 0; i < notes.Count; i++)
                {
                    GUI.Label(new Rect(x + pad, cy, inner, noteH), notes[i], noteStyle);
                    cy += noteH;
                }
            }
        }
    }

    // Raw pixels copied out of the captured texture.
    internal class RawImage
    {
        public byte[] Data;
        public int Width, Height, Bpp, R, G, B; // R/G/B = byte offset of each channel inside one pixel
    }

    // Small PNG encoder (8-bit RGB), so we don't depend on Unity's array-returning encoders.
    internal static class PngWriter
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        private static uint Crc(byte[] type, byte[] data, int dataLen)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = 0; i < type.Length; i++) c = CrcTable[(c ^ type[i]) & 0xFF] ^ (c >> 8);
            for (int i = 0; i < dataLen; i++) c = CrcTable[(c ^ data[i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        private static void WriteBe(Stream s, uint v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }

        private static void Chunk(Stream s, string type, byte[] data, int len)
        {
            byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
            WriteBe(s, (uint)len);
            s.Write(t, 0, t.Length);
            if (len > 0) s.Write(data, 0, len);
            WriteBe(s, Crc(t, data, len));
        }

        internal static byte[] Encode(RawImage img)
        {
            int w = img.Width, h = img.Height, bpp = img.Bpp;
            int stride = w * 3;

            // Unity stores rows bottom-to-top; PNG wants top-to-bottom. Each row starts with filter byte 0.
            var scan = new byte[(stride + 1) * h];
            for (int y = 0; y < h; y++)
            {
                int src = (h - 1 - y) * w * bpp;
                int dst = y * (stride + 1);
                scan[dst] = 0;
                for (int x = 0; x < w; x++)
                {
                    int sp = src + x * bpp;
                    int dp = dst + 1 + x * 3;
                    scan[dp]     = img.Data[sp + img.R];
                    scan[dp + 1] = img.Data[sp + img.G];
                    scan[dp + 2] = img.Data[sp + img.B];
                }
            }

            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
                    z.Write(scan, 0, scan.Length);
                compressed = ms.ToArray();
            }

            using (var outStream = new MemoryStream())
            {
                outStream.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);

                var ihdr = new byte[13];
                ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
                ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
                ihdr[8] = 8;  // bit depth
                ihdr[9] = 2;  // color type: RGB
                Chunk(outStream, "IHDR", ihdr, 13);
                Chunk(outStream, "IDAT", compressed, compressed.Length);
                Chunk(outStream, "IEND", new byte[0], 0);
                return outStream.ToArray();
            }
        }
    }

    // Native Windows "Save As" window (comdlg32). Returns null when cancelled.
    internal static class SaveDialog
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private class OpenFileName
        {
            public int structSize = Marshal.SizeOf(typeof(OpenFileName));
            public IntPtr owner = IntPtr.Zero;
            public IntPtr instance = IntPtr.Zero;
            public string filter;
            public string customFilter;
            public int maxCustFilter;
            public int filterIndex = 1;
            public IntPtr file = IntPtr.Zero;
            public int maxFile;
            public string fileTitle;
            public int maxFileTitle;
            public string initialDir;
            public string title;
            public int flags;
            public short fileOffset;
            public short fileExtension;
            public string defExt;
            public IntPtr custData = IntPtr.Zero;
            public IntPtr hook = IntPtr.Zero;
            public string templateName;
            public IntPtr reservedPtr = IntPtr.Zero;
            public int reservedInt;
            public int flagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetSaveFileNameW")]
        private static extern bool GetSaveFileName([In, Out] OpenFileName ofn);

        [DllImport("comdlg32.dll")]
        private static extern uint CommDlgExtendedError();

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
        private delegate IntPtr OfnHookProc(IntPtr hdlg, uint msg, IntPtr wParam, IntPtr lParam);

        // Kept in a static field so the garbage collector can't free it while the dialog is open.
        private static OfnHookProc hookProc = Hook;

        // The window the user is playing in (call this on the main thread, right after the key press).
        internal static IntPtr GetOwnerWindow()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero) return fg;
                return System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
            }
            catch { return IntPtr.Zero; }
        }

        // Makes the Save As window topmost and focused so it can't end up behind the game.
        private static IntPtr Hook(IntPtr hdlg, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == 0x0110) // WM_INITDIALOG
            {
                IntPtr top = GetParent(hdlg);
                if (top == IntPtr.Zero) top = hdlg;
                SetWindowPos(top, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0040); // TOPMOST, NOSIZE|NOMOVE|SHOWWINDOW
                SetForegroundWindow(top);
            }
            return IntPtr.Zero;
        }

        private const int OFN_HIDEREADONLY = 0x4, OFN_NOCHANGEDIR = 0x8, OFN_OVERWRITEPROMPT = 0x2,
                          OFN_PATHMUSTEXIST = 0x800, OFN_EXPLORER = 0x80000, OFN_ENABLEHOOK = 0x20;

        internal static string Show(IntPtr owner, string initialDir, string defaultName)
        {
            const int bufferChars = 4096;
            IntPtr buffer = Marshal.AllocHGlobal(bufferChars * 2);
            try
            {
                for (int i = 0; i < bufferChars; i++) Marshal.WriteInt16(buffer, i * 2, 0);
                for (int i = 0; i < defaultName.Length && i < bufferChars - 1; i++)
                    Marshal.WriteInt16(buffer, i * 2, (short)defaultName[i]);

                var ofn = new OpenFileName
                {
                    owner = owner,
                    filter = "PNG image (*.png)\0*.png\0All files (*.*)\0*.*\0\0",
                    file = buffer,
                    maxFile = bufferChars,
                    initialDir = initialDir,
                    title = "Save screenshot",
                    defExt = "png",
                    hook = Marshal.GetFunctionPointerForDelegate(hookProc),
                    flags = OFN_EXPLORER | OFN_ENABLEHOOK | OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR | OFN_HIDEREADONLY
                };

                if (!GetSaveFileName(ofn))
                {
                    uint err = CommDlgExtendedError();
                    if (err != 0) throw new InvalidOperationException("Save As window error 0x" + err.ToString("X"));
                    return null; // cancelled
                }

                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                GC.KeepAlive(hookProc);
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    internal static class PhotoState
    {
        internal static bool MenuVisible;
        internal static bool InputBroken;
        internal static int SuppressMenuFrame = -1;
        internal static UnityEngine.Object BlockSource;

        internal static bool HudHidden;
        internal static bool Frozen;
        internal static bool PostFxOff;
        internal static bool FreeCam;
        internal static bool FovActive;
        internal static float FovValue;

        private static float prevTimeScale = 1f;
        private static float lastTick = -100f;
        private static float lastFreezeCheck = -100f;
        private static float lastScan = -100f;
        private static string lastShotName;
        private static float lastShotTime = -100f;
        private static string freezeNotice;
        private static float freezeNoticeTime = -100f;
        private static string toastText;
        private static float toastTime = -100f;

        private static readonly Dictionary<int, Canvas> hiddenCanvases = new Dictionary<int, Canvas>();
        private static readonly Dictionary<int, Volume> disabledVolumes = new Dictionary<int, Volume>();

        // free camera
        private static Camera fcCam;
        private static CinemachineBrain fcBrain;
        private static bool brainWasEnabled;
        private static float yaw, pitch;
        private static readonly List<PlayerInputPasser> blockedPassers = new List<PlayerInputPasser>();
        private static readonly Dictionary<int, KeyValuePair<PlayerMovement, bool>> blockedMovements =
            new Dictionary<int, KeyValuePair<PlayerMovement, bool>>();

        // fov
        private static Camera fovCam;
        private static CinemachineCamera fovCin;
        private static float fovOriginalLens;
        private static bool hasOriginalLens;

        internal static string ScreenshotDir => Path.Combine(Paths.BepInExRootPath, "screenshots");

        // ---------- Input helpers (legacy Input class) ----------

        internal static bool Down(KeyCode key)
        {
            if (TypingInTextField()) return false; // keyboard belongs to a text field (e.g. Textchat)
            try { return Input.GetKeyDown(key); }
            catch (Exception e) { MarkInputBroken(e); return false; }
        }

        internal static bool Held(KeyCode key)
        {
            if (TypingInTextField()) return false; // keyboard belongs to a text field (e.g. Textchat)
            try { return Input.GetKey(key); }
            catch (Exception e) { MarkInputBroken(e); return false; }
        }

        private static float Axis(string name)
        {
            try { return Input.GetAxisRaw(name); }
            catch (Exception e) { MarkInputBroken(e); return 0f; }
        }

        private static float Scroll()
        {
            try { return Input.mouseScrollDelta.y; }
            catch (Exception e) { MarkInputBroken(e); return 0f; }
        }

        // True while the cursor is inside a text input field (Textchat's chat box, the game's own
        // code entry, etc.). While that is the case the keys are meant for typing, so keybinds
        // must not fire. Same check Textchat itself uses before opening its own UI.
        internal static bool TypingInTextField()
        {
            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es == null) return false;
                var sel = es.currentSelectedGameObject;
                if (sel == null) return false;
                var field = sel.GetComponent<TMPro.TMP_InputField>();
                return field != null && field.isFocused;
            }
            catch
            {
                return false;
            }
        }

        private static void MarkInputBroken(Exception e)
        {
            if (InputBroken) return;
            InputBroken = true;
            Plugin.Logger.LogWarning("Input polling failed, hotkeys disabled (legacy Input may be off): " + e.Message);
        }

        internal static void Toast(string text)
        {
            toastText = text;
            toastTime = Time.realtimeSinceStartup;
            Plugin.Logger.LogInfo(text);
        }

        internal static string ActiveToast() =>
            toastText != null && Time.realtimeSinceStartup - toastTime < 5f ? toastText : null;

        // ---------- Screenshot ----------

        private static volatile bool dialogOpen;
        private static readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();

        // Work finished on the dialog thread is applied here, on Unity's main thread.
        internal static void RunQueued()
        {
            Action a;
            while (mainThreadQueue.TryDequeue(out a))
            {
                try { a(); }
                catch (Exception e) { Plugin.Logger.LogError(e); }
            }
        }

        private static volatile bool capturing;
        private static float captureStart = -100f;
        private static float flashStart = -100f;
        private static int lastScene = int.MinValue;
        internal static bool GridOn;
        internal static PhotoModeBehaviour Instance;

        internal static void ToggleGrid() { GridOn = !GridOn; }

        internal static float FlashAlpha()
        {
            if (!Plugin.ShutterFlash.Value) return 0f;
            float t = Time.realtimeSinceStartup - flashStart;
            if (t < 0f || t > 0.2f) return 0f;
            return 0.55f * (1f - t / 0.2f);
        }

        internal static void TakeScreenshot()
        {
            if (capturing || dialogOpen)
            {
                Toast("Finish the current screenshot first.");
                return;
            }

            var host = Instance;
            if (host == null)
            {
                Toast("Screenshot failed: plugin component is not ready yet.");
                return;
            }

            try
            {
                string name = $"photo_{DateTime.Now:yyyyMMdd_HHmmss}.png";

                // Skip drawing the menu this frame so it is not in the picture.
                SuppressMenuFrame = Time.frameCount;
                capturing = true;
                captureStart = Time.realtimeSinceStartup;
                Toast("Capturing screenshot...");

                host.StartCoroutine(CaptureRoutine(name).WrapToIl2Cpp());
            }
            catch (Exception e)
            {
                capturing = false;
                SuppressMenuFrame = -1;
                Plugin.Logger.LogError("Screenshot failed to start: " + e);
                Toast("Screenshot failed: " + e.Message);
            }
        }

        // The image can only be read after the frame has finished rendering.
        private static IEnumerator CaptureRoutine(string name)
        {
            yield return new WaitForEndOfFrame();

            RawImage image = null;
            try
            {
                var tex = ScreenCapture.CaptureScreenshotAsTexture(Math.Min(4, Math.Max(1, Plugin.SuperSize.Value)));
                if (tex == null) throw new InvalidOperationException("the capture returned nothing");

                try
                {
                    // Read the pixels straight from the texture's memory. (EncodeToPNG and
                    // GetPixels32 return arrays, and those fail in this game's generated bindings.)
                    var img = new RawImage { Width = tex.width, Height = tex.height };
                    var format = tex.format;

                    switch (format)
                    {
                        case TextureFormat.RGB24:  img.Bpp = 3; img.R = 0; img.G = 1; img.B = 2; break;
                        case TextureFormat.RGBA32: img.Bpp = 4; img.R = 0; img.G = 1; img.B = 2; break;
                        case TextureFormat.BGRA32: img.Bpp = 4; img.R = 2; img.G = 1; img.B = 0; break;
                        case TextureFormat.ARGB32: img.Bpp = 4; img.R = 1; img.G = 2; img.B = 3; break;
                        default: throw new InvalidOperationException("unsupported capture format " + format);
                    }

                    IntPtr ptr = tex.GetWritableImageData(0);
                    long size = (long)tex.GetImageDataSize();
                    long need = (long)img.Width * img.Height * img.Bpp;
                    if (ptr == IntPtr.Zero || size < need)
                        throw new InvalidOperationException($"no pixel data (have {size} bytes, need {need})");

                    img.Data = new byte[need];
                    Marshal.Copy(ptr, img.Data, 0, (int)need);
                    image = img;
                }
                finally
                {
                    UnityEngine.Object.Destroy(tex);
                }
            }
            catch (Exception e)
            {
                capturing = false;
                Plugin.Logger.LogError("Screenshot capture failed: " + e);
                Toast("Screenshot failed: " + e.Message);
                yield break;
            }

            capturing = false;
            FinishCapture(image, name);
        }

        private static void FinishCapture(RawImage image, string name)
        {
            try
            {
                flashStart = Time.realtimeSinceStartup;
                Directory.CreateDirectory(ScreenshotDir);

                bool ask = Plugin.AskWhereToSave.Value;
                string startDir = Plugin.LastFolder.Value;
                if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir)) startDir = ScreenshotDir;
                IntPtr owner = ask ? SaveDialog.GetOwnerWindow() : IntPtr.Zero;

                Plugin.Logger.LogInfo($"Screenshot captured ({image.Width}x{image.Height}). " +
                                      (ask ? $"Opening Save As (owner window 0x{owner.ToInt64():X})." : "Saving to the screenshots folder."));
                if (ask) Toast("Choose where to save the screenshot (Save As window).");

                // Encoding and the dialog run off the main thread so the game doesn't hitch.
                dialogOpen = true;
                var thread = new Thread(() => SaveFlow(image, name, startDir, owner, ask))
                {
                    IsBackground = true,
                    Name = "PhotoMode save"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch (Exception e)
            {
                dialogOpen = false;
                Plugin.Logger.LogError("Saving the screenshot failed: " + e);
                Toast("Saving failed: " + e.Message);
            }
        }

        // Runs on a worker thread: no Unity API calls in here, results go through mainThreadQueue.
        private static void SaveFlow(RawImage image, string defaultName, string startDir, IntPtr owner, bool ask)
        {
            byte[] png = null;
            try
            {
                png = PngWriter.Encode(image);

                string chosen;
                if (ask)
                {
                    chosen = SaveDialog.Show(owner, startDir, defaultName);
                    Plugin.Logger.LogInfo(chosen == null ? "Save As cancelled." : "Save As chosen: " + chosen);
                    if (chosen == null)
                    {
                        mainThreadQueue.Enqueue(() => Toast("Screenshot discarded (Save As cancelled)."));
                        return;
                    }
                }
                else
                {
                    chosen = UniquePath(Path.Combine(ScreenshotDir, defaultName));
                }

                if (!chosen.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) chosen += ".png";
                string folder = Path.GetDirectoryName(chosen);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

                File.WriteAllBytes(chosen, png);
                Plugin.Logger.LogInfo("Screenshot saved: " + chosen);

                string finalPath = chosen;
                mainThreadQueue.Enqueue(() =>
                {
                    lastShotName = Path.GetFileName(finalPath);
                    lastShotTime = Time.realtimeSinceStartup;
                    if (ask && !string.IsNullOrEmpty(folder)) Plugin.LastFolder.Value = folder;
                    Toast("Saved: " + finalPath);
                });
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("Saving failed: " + e);

                // Don't lose the photo: keep it in the default folder if we got as far as encoding it.
                if (png != null)
                {
                    string fallback = Path.Combine(ScreenshotDir, defaultName);
                    try
                    {
                        Directory.CreateDirectory(ScreenshotDir);
                        File.WriteAllBytes(fallback, png);
                        mainThreadQueue.Enqueue(() => Toast("Save As failed. Saved to " + fallback));
                        return;
                    }
                    catch (Exception e2) { Plugin.Logger.LogError("Fallback save failed too: " + e2); }
                }
                mainThreadQueue.Enqueue(() => Toast("Could not save the screenshot (see log)."));
            }
            finally
            {
                dialogOpen = false;
            }
        }

        private static string UniquePath(string path)
        {
            if (!File.Exists(path)) return path;

            string dir = Path.GetDirectoryName(path);
            string stem = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 2; i < 1000; i++)
            {
                string candidate = Path.Combine(dir, stem + "_" + i + ext);
                if (!File.Exists(candidate)) return candidate;
            }
            return path;
        }

        internal static string ScreenshotStatus()
        {
            if (capturing) return "<color=#FFD166>CAPTURING</color>";
            if (dialogOpen) return Plugin.AskWhereToSave.Value ? "<color=#FFD166>CHOOSING...</color>" : "<color=#FFD166>SAVING...</color>";
            if (lastShotName != null && Time.realtimeSinceStartup - lastShotTime < 4f)
                return "<color=#7CFC7C>SAVED</color>";
            return "<color=#8C95A3>READY</color>";
        }

        // ---------- HUD ----------

        internal static void ToggleHud()
        {
            try
            {
                if (HudHidden) ShowHud(); else HideHud();
            }
            catch (Exception e) { Plugin.Logger.LogError(e); }
        }

        private static bool IsKept(Canvas c)
        {
            string a = c.gameObject.name ?? "";
            string b = c.transform.root != null ? (c.transform.root.name ?? "") : "";
            foreach (var part in Plugin.KeepCanvasNames.Value.Split(','))
            {
                string k = part.Trim();
                if (k.Length == 0) continue;
                if (a.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    b.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static int HideCanvasesNow()
        {
            int count = 0;
            var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>(false);
            for (int i = 0; i < canvases.Length; i++)
            {
                var c = canvases[i];
                if (c == null || !c.enabled || !c.isRootCanvas) continue;
                if (c.renderMode == RenderMode.WorldSpace && !Plugin.HideWorldSpaceUi.Value) continue;
                if (IsKept(c)) continue;

                hiddenCanvases[c.GetInstanceID()] = c;
                c.enabled = false;
                count++;
            }
            return count;
        }

        private static void HideHud()
        {
            int n = HideCanvasesNow();
            HudHidden = true;
            Plugin.Logger.LogInfo($"HUD hidden ({n} canvases).");
        }

        private static void ShowHud()
        {
            int n = 0;
            foreach (var c in hiddenCanvases.Values)
            {
                if (c == null) continue;
                c.enabled = true;
                n++;
            }
            hiddenCanvases.Clear();
            HudHidden = false;
            Plugin.Logger.LogInfo($"HUD restored ({n} canvases).");
        }

        // ---------- Freeze time ----------

        private static bool OthersPresent()
        {
            try { return UnityEngine.Object.FindObjectsOfType<PlayerRef>(false).Length > 1; }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("Could not count players, treating session as multiplayer: " + e.Message);
                return true;
            }
        }

        private static void FreezeNotice(string text)
        {
            freezeNotice = text;
            freezeNoticeTime = Time.realtimeSinceStartup;
            Plugin.Logger.LogInfo(text);
        }

        internal static void ToggleFreeze()
        {
            try
            {
                if (Frozen) { Unfreeze(); return; }

                if (OthersPresent())
                {
                    FreezeNotice("Freeze blocked: other players are in the session (it would desync you).");
                    return;
                }

                prevTimeScale = Time.timeScale > 0f ? Time.timeScale : 1f;
                Frozen = true;
                Time.timeScale = 0f;
                Plugin.Logger.LogInfo("Time frozen.");
            }
            catch (Exception e) { Plugin.Logger.LogError(e); }
        }

        private static void Unfreeze()
        {
            Frozen = false;
            Time.timeScale = prevTimeScale;
            Plugin.Logger.LogInfo("Time resumed.");
        }

        internal static string FreezeStatus()
        {
            if (!Frozen && Time.realtimeSinceStartup - freezeNoticeTime < 4f && freezeNotice != null)
                return "<color=#FFB347>BLOCKED (others online)</color>";
            return Frozen ? "<color=#7CFC7C>ON</color>" : "<color=#9A9A9A>OFF</color>";
        }

        // ---------- Post-processing ----------

        internal static void TogglePostFx()
        {
            try
            {
                if (PostFxOff)
                {
                    int n = 0;
                    foreach (var v in disabledVolumes.Values)
                    {
                        if (v == null) continue;
                        v.enabled = true;
                        n++;
                    }
                    disabledVolumes.Clear();
                    PostFxOff = false;
                    Plugin.Logger.LogInfo($"Post-processing restored ({n} volumes).");
                }
                else
                {
                    int n = DisableVolumesNow();
                    PostFxOff = true;
                    Plugin.Logger.LogInfo($"Post-processing off ({n} volumes).");
                }
            }
            catch (Exception e) { Plugin.Logger.LogError(e); }
        }

        private static int DisableVolumesNow()
        {
            int count = 0;
            var volumes = UnityEngine.Object.FindObjectsOfType<Volume>(false);
            for (int i = 0; i < volumes.Length; i++)
            {
                var v = volumes[i];
                if (v == null || !v.enabled) continue;
                disabledVolumes[v.GetInstanceID()] = v;
                v.enabled = false;
                count++;
            }
            return count;
        }

        // ---------- The game's own clean-capture camera mode ----------

        private static CameraManager camMgr;
        private static float lastMgrSearch = -100f;
        private static bool cleanCaptureCached;
        private static bool? originalCleanCapture;

        // Never search the scene on every call: keep a reference and only re-search rarely.
        private static CameraManager GetCameraManager(bool force)
        {
            if (camMgr != null) return camMgr;

            float now = Time.realtimeSinceStartup;
            if (!force && now - lastMgrSearch < 2f) return null;
            lastMgrSearch = now;

            camMgr = UnityEngine.Object.FindObjectOfType<CameraManager>(force);
            return camMgr;
        }

        // Cheap: the value is refreshed a couple of times per second in Tick().
        internal static bool CleanCaptureOn() => cleanCaptureCached;

        internal static void ToggleCleanCapture()
        {
            try
            {
                var cam = GetCameraManager(true);
                if (cam == null)
                {
                    Plugin.Logger.LogWarning("CameraManager not found in the current scene.");
                    return;
                }

                originalCleanCapture ??= cam.CleanCaptureActive;
                bool on = !cam.CleanCaptureActive;
                cam.SetCleanCaptureActive(on);
                cam.SetCleanCaptureOrbitZoomEnabled(on);
                cleanCaptureCached = on;
                Plugin.Logger.LogInfo("Clean capture " + (on ? "ON" : "OFF"));
            }
            catch (Exception e) { Plugin.Logger.LogError(e); }
        }

        // ---------- Camera lookup shared by free cam and FOV ----------

        private static Camera FindGameCamera(out CinemachineCamera cin)
        {
            cin = null;
            var mgr = GetCameraManager(true);
            Camera cam = null;
            if (mgr != null)
            {
                cam = mgr.cam;
                cin = mgr.cinCam;
            }
            if (cam == null) cam = Camera.main;
            return cam;
        }

        private static float NormalizeAngle(float a)
        {
            while (a > 180f) a -= 360f;
            while (a < -180f) a += 360f;
            return a;
        }

        // ---------- Free fly camera ----------

        internal static void ToggleFreeCam()
        {
            try
            {
                if (FreeCam) ExitFreeCam("Free camera off.");
                else EnterFreeCam();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError(e);
                try { ExitFreeCam("Free camera stopped after an error."); } catch { }
            }
        }

        private static void EnterFreeCam()
        {
            var cam = FindGameCamera(out _);
            if (cam == null)
            {
                Toast("Free camera: no camera found in this scene.");
                return;
            }

            fcCam = cam;
            fcBrain = cam.GetComponent<CinemachineBrain>();
            if (fcBrain == null) fcBrain = UnityEngine.Object.FindObjectOfType<CinemachineBrain>(true);

            if (fcBrain != null)
            {
                brainWasEnabled = fcBrain.enabled;
                fcBrain.enabled = false; // stop the game's camera rig from moving the camera
            }
            else
            {
                Plugin.Logger.LogWarning("No CinemachineBrain found; the free camera may fight the game's camera.");
            }

            var euler = cam.transform.eulerAngles;
            pitch = Mathf.Clamp(NormalizeAngle(euler.x), -89f, 89f);
            yaw = euler.y;

            BlockPlayer();
            FreeCam = true;
            Plugin.Logger.LogInfo("Free camera on. Player controls blocked.");
        }

        private static void ExitFreeCam(string message)
        {
            FreeCam = false;

            if (fcBrain != null) fcBrain.enabled = brainWasEnabled;
            fcBrain = null;
            fcCam = null;

            UnblockPlayer();
            Plugin.Logger.LogInfo(message);
        }

        // Uses the game's own movement-block list, and BlockInput on the local player's movement.
        private static void BlockPlayer()
        {
            blockedPassers.Clear();
            blockedMovements.Clear();

            var passers = UnityEngine.Object.FindObjectsOfType<PlayerInputPasser>(false);
            for (int i = 0; i < passers.Length; i++)
            {
                var p = passers[i];
                if (p == null) continue;
                p.AddMovementBlock(BlockSource);
                blockedPassers.Add(p);
            }

            var moves = UnityEngine.Object.FindObjectsOfType<PlayerMovement>(false);
            for (int i = 0; i < moves.Length; i++)
            {
                var m = moves[i];
                if (m == null) continue;

                var pr = m.playerRef;
                if (pr != null && !pr.IsOwner) continue; // only the local player

                blockedMovements[m.GetInstanceID()] = new KeyValuePair<PlayerMovement, bool>(m, m.BlockInput);
                m.BlockInput = true;
            }

            Plugin.Logger.LogInfo($"Blocked {blockedPassers.Count} input passer(s) and {blockedMovements.Count} movement component(s).");
        }

        private static void UnblockPlayer()
        {
            foreach (var p in blockedPassers)
                if (p != null) p.RemoveMovementBlock(BlockSource);
            blockedPassers.Clear();

            foreach (var kv in blockedMovements.Values)
                if (kv.Key != null) kv.Key.BlockInput = kv.Value;
            blockedMovements.Clear();
        }

        internal static void FreeCamUpdate()
        {
            if (!FreeCam) return;

            if (fcCam == null)
            {
                ExitFreeCam("Free camera stopped: the camera no longer exists (scene change?).");
                return;
            }

            try
            {
                float dt = Time.unscaledDeltaTime; // works while time is frozen
                float sens = Plugin.LookSensitivity.Value;

                yaw += Axis("Mouse X") * sens;
                pitch = Mathf.Clamp(pitch - Axis("Mouse Y") * sens, -89f, 89f);
                Quaternion rot = Quaternion.Euler(pitch, yaw, 0f);

                float speed = Plugin.FreeCamSpeed.Value;
                if (Held(KeyCode.LeftShift)) speed *= Plugin.FreeCamFast.Value;
                if (Held(KeyCode.LeftAlt)) speed *= Plugin.FreeCamSlow.Value;

                Vector3 move = Vector3.zero;
                if (Held(KeyCode.W)) move += Vector3.forward;
                if (Held(KeyCode.S)) move -= Vector3.forward;
                if (Held(KeyCode.D)) move += Vector3.right;
                if (Held(KeyCode.A)) move -= Vector3.right;

                Vector3 delta = rot * move;
                if (Held(KeyCode.Space)) delta += Vector3.up;
                if (Held(KeyCode.LeftControl)) delta -= Vector3.up;

                var t = fcCam.transform;
                t.rotation = rot;
                t.position = t.position + delta * (speed * dt);

                float wheel = Scroll();
                if (wheel != 0f) AdjustFov(-wheel * Plugin.FovWheelStep.Value);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError(e);
                ExitFreeCam("Free camera stopped after an error.");
            }
        }

        // ---------- Field of view ----------

        internal static string FovStatus() =>
            FovActive ? $"<color=#7CFC7C>{FovValue:0}°</color>" : "<color=#9A9A9A>AUTO</color>";

        private static bool EnsureFovCamera()
        {
            if (fovCam == null) fovCam = FindGameCamera(out fovCin);
            return fovCam != null;
        }

        private static void AdjustFov(float delta)
        {
            if (!EnsureFovCamera()) return;

            if (!FovActive)
            {
                FovValue = fovCam.fieldOfView;
                hasOriginalLens = false;
                if (fovCin != null)
                {
                    fovOriginalLens = fovCin.Lens.FieldOfView;
                    hasOriginalLens = true;
                }
                FovActive = true;
            }

            FovValue = Mathf.Clamp(FovValue + delta, Plugin.FovMin.Value, Plugin.FovMax.Value);
        }

        private static void ResetFov()
        {
            if (!FovActive) return;
            FovActive = false;

            if (fovCin != null && hasOriginalLens)
            {
                var lens = fovCin.Lens;
                lens.FieldOfView = fovOriginalLens;
                fovCin.Lens = lens;
            }
            Plugin.Logger.LogInfo("FOV handed back to the game.");
        }

        internal static void FovUpdate()
        {
            try
            {
                if (!InputBroken)
                {
                    int dir = 0;
                    if (Held(Plugin.KeyFovUp.Value)) dir += 1;
                    if (Held(Plugin.KeyFovDown.Value)) dir -= 1;
                    if (dir != 0) AdjustFov(dir * Plugin.FovSpeed.Value * Time.unscaledDeltaTime);

                    if (Down(Plugin.KeyFovReset.Value)) ResetFov();
                }

                if (!FovActive) return;

                if (fovCam == null && !EnsureFovCamera()) return;

                // Set both the real camera (wins for rendering) and Cinemachine's lens
                // (so the camera rig agrees with it on its own update).
                fovCam.fieldOfView = FovValue;
                if (fovCin != null)
                {
                    var lens = fovCin.Lens;
                    lens.FieldOfView = FovValue;
                    fovCin.Lens = lens;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("FOV override failed and was turned off: " + e);
                FovActive = false;
            }
        }

        internal static void RestoreForUnload()
        {
            if (FreeCam) ExitFreeCam("Free camera off.");
            if (Frozen) Unfreeze();
            if (HudHidden) ShowHud();
            if (PostFxOff) TogglePostFx();
            if (FovActive) ResetFov();
            if (originalCleanCapture is bool original && camMgr != null)
            {
                camMgr.SetCleanCaptureActive(original);
                camMgr.SetCleanCaptureOrbitZoomEnabled(original);
            }
            originalCleanCapture = null;
        }

        private static void ResetForNewScene()
        {
            Plugin.Logger.LogInfo("Scene changed: resetting photo mode state.");

            try { if (FreeCam) ExitFreeCam("Free camera off (scene changed)."); }
            catch (Exception e) { Plugin.Logger.LogError(e); }

            if (Frozen) Unfreeze();

            hiddenCanvases.Clear();
            HudHidden = false;
            disabledVolumes.Clear();
            PostFxOff = false;

            FovActive = false;
            fovCam = null;
            fovCin = null;
            hasOriginalLens = false;

            camMgr = null;
            cleanCaptureCached = false;
            originalCleanCapture = null;

            Toast("Scene changed: photo mode effects were reset.");
        }

        // ---------- Periodic work ----------

        internal static void Tick()
        {
            float now = Time.unscaledTime;
            if (now - lastTick < 0.5f) return;
            lastTick = now;

            // A capture that never finishes must not block the next one.
            if (capturing && Time.realtimeSinceStartup - captureStart > 5f)
            {
                capturing = false;
                Toast("Screenshot timed out, try again.");
            }

            // A scene change destroys what we were holding on to, so reset cleanly.
            int scene = SceneManager.GetActiveScene().handle;
            if (lastScene != int.MinValue && scene != lastScene) ResetForNewScene();
            lastScene = scene;

            // Cached so the menu never has to query the game.
            var mgr = GetCameraManager(false);
            cleanCaptureCached = mgr != null && mgr.CleanCaptureActive;

            // Scene scans are the expensive part, so keep them rare.
            if (now - lastScan >= 2f)
            {
                lastScan = now;
                if (HudHidden && Plugin.RescanWhileHidden.Value) HideCanvasesNow();
                if (PostFxOff) DisableVolumesNow();
            }

            // If someone joins while time is frozen, resume right away.
            if (Frozen && now - lastFreezeCheck >= 1f)
            {
                lastFreezeCheck = now;
                if (OthersPresent())
                {
                    Unfreeze();
                    FreezeNotice("Time resumed: another player joined the session.");
                }
            }
        }
    }
}
