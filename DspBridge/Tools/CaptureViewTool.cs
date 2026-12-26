using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;

namespace DspBridge.Tools
{
    /// <summary>
    /// Off-screen background screenshot tool (L0 read-only, menu-capable).
    ///
    /// Default path (includeUi=false): renders the 3D scene directly via GameCamera.main into
    /// a temporary RenderTexture using the same instanced batch draw pipeline as vanilla
    /// GameCamera.CaptureScreenshot. Works even when the game window is occluded, off-screen,
    /// or minimized -- zero foreground activation, zero physical mouse/keyboard use.
    ///
    /// Optional includeUi=true: uses Win32 PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT) into a
    /// DIB section (no System.Drawing dependency) when the window is not minimized.
    /// </summary>
    internal sealed class CaptureViewTool : IGameToolHandler, IMenuCapableTool
    {
        private const int MaxInlinePngBytes = 512 * 1024;
        private static readonly FieldInfo GameLayerMaskField =
            typeof(GameCamera).GetField("gameLayerMask", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public string Name => "capture_view";
        public int TimeoutMs => 15000;

        public IGameToolJob Start(JsonValue args)
        {
            var width = Clamp(args["width"].AsInt(1280), 160, 1920);
            var height = Clamp(args["height"].AsInt(720), 160, 1080);
            var includeUi = args["includeUi"].AsBool(false);
            var entityId = args["entityId"].AsInt(0);
            var planetId = args["planetId"].AsInt(0);
            var distance = (float)Math.Max(3.0, Math.Min(200.0, args["distance"].AsDouble(18.0)));
            var pitchDeg = (float)Math.Max(5.0, Math.Min(88.0, args["pitchDeg"].AsDouble(45.0)));
            var yawDeg = (float)args["yawDeg"].AsDouble(0.0);
            var returnBase64 = args["returnBase64"].AsBool(false);
            var fileName = args["fileName"].AsString("");

            var outPath = ResolveOutputPath(fileName);
            return new OneShotJob(() =>
            {
                byte[] pngBytes;
                int actualW;
                int actualH;
                double nonBlackRatio;
                string method;
                string warning = "";

                if (includeUi)
                {
                    pngBytes = CaptureWindowPrintWindow(out actualW, out actualH, out nonBlackRatio, out warning);
                    if (pngBytes != null)
                    {
                        method = "print_window_ui";
                    }
                    else
                    {
                        // Minimized or PrintWindow unavailable: fall back cleanly to off-screen 3D RenderTexture.
                        pngBytes = CaptureRenderTexture(width, height, planetId, entityId, distance, pitchDeg, yawDeg,
                            out actualW, out actualH, out nonBlackRatio);
                        method = "render_texture_fallback";
                    }
                }
                else
                {
                    pngBytes = CaptureRenderTexture(width, height, planetId, entityId, distance, pitchDeg, yawDeg,
                        out actualW, out actualH, out nonBlackRatio);
                    method = "render_texture";
                }

                var dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(outPath, pngBytes);

                var o = JsonValue.NewObject();
                o.Set("path", outPath);
                o.Set("method", method);
                o.Set("width", actualW);
                o.Set("height", actualH);
                o.Set("bytes", pngBytes.Length);
                o.Set("nonBlackRatio", Math.Round(nonBlackRatio, 4));
                o.Set("includeUi", includeUi);
                o.Set("isFocused", Application.isFocused);
                if (entityId > 0) o.Set("entityId", entityId);
                if (!string.IsNullOrEmpty(warning)) o.Set("warning", warning);

                if (returnBase64)
                {
                    if (pngBytes.Length <= MaxInlinePngBytes)
                    {
                        o.Set("mimeType", "image/png");
                        o.Set("base64", Convert.ToBase64String(pngBytes));
                    }
                    else
                    {
                        o.Set("base64Omitted", "png_exceeds_512kb_cap");
                    }
                }

                o.Set("display", "已离屏截图 " + actualW + "x" + actualH + " (" + method + ", "
                                 + pngBytes.Length + " bytes, nonBlack=" + Math.Round(nonBlackRatio * 100.0, 1) + "%) -> " + outPath);
                return new GameToolJobResult { Data = o };
            });
        }

        private static string ResolveOutputPath(string rawFileName)
        {
            var captureDir = Path.Combine(BridgePlugin.GameRoot, "BepInEx", "DspBridge-captures");
            if (string.IsNullOrWhiteSpace(rawFileName))
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                return Path.Combine(captureDir, "capture-" + stamp + ".png");
            }

            var name = rawFileName.Trim();
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf("..", StringComparison.Ordinal) >= 0 || name.IndexOf(':') >= 0)
            {
                throw new ToolErrorException("bad_file_name", "fileName 不能包含路径分隔符、冒号或 '..'（统一写入 BepInEx\\DspBridge-captures\\）");
            }
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ToolErrorException("bad_file_name", "fileName 包含非法文件名字符");
            }
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                name += ".png";
            }
            return Path.Combine(captureDir, name);
        }

        private static byte[] CaptureRenderTexture(
            int width, int height, int planetId, int entityId,
            float distance, float pitchDeg, float yawDeg,
            out int actualW, out int actualH, out double nonBlackRatio)
        {
            var cam = GameCamera.main ?? Camera.main;
            if (cam == null)
            {
                throw new ToolErrorException("camera_unavailable", "找不到主相机（GameCamera.main / Camera.main）");
            }

            var prevTarget = cam.targetTexture;
            var prevMask = cam.cullingMask;
            var prevActive = RenderTexture.active;
            var prevPos = cam.transform.position;
            var prevRot = cam.transform.rotation;

            RenderTexture rt = null;
            Texture2D tex = null;

            try
            {
                // Optional focus pose around a building entity (restored in finally).
                if (entityId > 0 && GameRefs.IsInGame && GameMain.data != null)
                {
                    PlanetData planet = null;
                    if (planetId > 0 && GameMain.galaxy != null)
                    {
                        planet = GameMain.galaxy.PlanetById(planetId);
                    }
                    else
                    {
                        planet = GameMain.localPlanet ?? GameMain.data.localPlanet;
                    }
                    var factory = planet != null ? planet.factory : null;
                    if (factory != null && factory.entityPool != null && entityId < factory.entityPool.Length)
                    {
                        var entity = factory.entityPool[entityId];
                        if (entity.id == entityId && entity.protoId > 0)
                        {
                            AimCameraAtEntity(cam, entity, distance, pitchDeg, yawDeg);
                        }
                    }
                }

                var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                    ? RenderTextureFormat.ARGBHalf
                    : RenderTextureFormat.ARGB32;
                rt = new RenderTexture(width, height, 24, format);
                cam.targetTexture = rt;

                var inst = GameCamera.instance;
                if (inst != null && GameLayerMaskField != null)
                {
                    try
                    {
                        var rawMask = GameLayerMaskField.GetValue(inst);
                        if (rawMask != null) cam.cullingMask = Convert.ToInt32(rawMask, CultureInfo.InvariantCulture);
                    }
                    catch (Exception) { }
                }

                if (GameRefs.IsInGame && GameMain.data != null)
                {
                    try
                    {
                        var lp = GameMain.data.localPlanet;
                        if (lp != null && lp.factoryLoaded && lp.factoryModel != null)
                        {
                            lp.factoryModel.DrawInstancedBatches(cam, forceRender: true);
                        }
                    }
                    catch (Exception) { }

                    try
                    {
                        if (GameMain.logic != null)
                        {
                            GameMain.logic.Draw(disableLogisticShip: true, disableTrash: true);
                            GameMain.logic.DrawPost();
                        }
                    }
                    catch (Exception) { }

                    try
                    {
                        var sector = GameMain.data.spaceSector;
                        if (sector != null && sector.model != null)
                        {
                            sector.model.DrawInstancedBatches(cam, forceRender: true);
                        }
                    }
                    catch (Exception) { }
                }

                cam.Render();

                RenderTexture.active = rt;
                tex = new Texture2D(width, height, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                tex.Apply();

                nonBlackRatio = MeasureNonBlack(tex);
                actualW = width;
                actualH = height;
                var png = ImageConversion.EncodeToPNG(tex);
                if (png == null || png.Length == 0)
                {
                    throw new ToolErrorException("capture_failed", "ImageConversion.EncodeToPNG 返回空数据");
                }
                return png;
            }
            finally
            {
                try { cam.targetTexture = prevTarget; } catch (Exception) { }
                try { cam.cullingMask = prevMask; } catch (Exception) { }
                try { cam.transform.position = prevPos; } catch (Exception) { }
                try { cam.transform.rotation = prevRot; } catch (Exception) { }
                try { RenderTexture.active = prevActive; } catch (Exception) { }
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (rt != null) UnityEngine.Object.Destroy(rt);
            }
        }

        private static void AimCameraAtEntity(Camera cam, EntityData entity, float distance, float pitchDeg, float yawDeg)
        {
            var target = entity.pos;
            var up = target.sqrMagnitude > 0.001f ? target.normalized : Vector3.up;
            var northRef = Math.Abs(Vector3.Dot(up, Vector3.up)) > 0.98f ? Vector3.forward : Vector3.up;
            var east = Vector3.Cross(northRef, up).normalized;
            var north = Vector3.Cross(up, east).normalized;

            var pitchRad = pitchDeg * Mathf.Deg2Rad;
            var yawRad = yawDeg * Mathf.Deg2Rad;
            var horiz = (north * Mathf.Cos(yawRad) + east * Mathf.Sin(yawRad)) * Mathf.Cos(pitchRad);
            var dir = (horiz + up * Mathf.Sin(pitchRad)).normalized;
            cam.transform.position = target + dir * distance;
            cam.transform.LookAt(target, up);
        }

        private static double MeasureNonBlack(Texture2D tex)
        {
            var pixels = tex.GetPixels32();
            var w = tex.width;
            var h = tex.height;
            var step = Math.Max(1, Math.Min(w, h) / 40);
            var total = 0;
            var nonBlack = 0;
            for (var y = 0; y < h; y += step)
            {
                var row = y * w;
                for (var x = 0; x < w; x += step)
                {
                    var c = pixels[row + x];
                    total++;
                    if (c.r + c.g + c.b > 24) nonBlack++;
                }
            }
            return total > 0 ? (double)nonBlack / total : 0.0;
        }

        private static double MeasureNonBlack(Color32[] pixels, int w, int h)
        {
            var step = Math.Max(1, Math.Min(w, h) / 40);
            var total = 0;
            var nonBlack = 0;
            for (var y = 0; y < h; y += step)
            {
                var row = y * w;
                for (var x = 0; x < w; x += step)
                {
                    var c = pixels[row + x];
                    total++;
                    if (c.r + c.g + c.b > 24) nonBlack++;
                }
            }
            return total > 0 ? (double)nonBlack / total : 0.0;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        // ------------------------------------------------------------------ Win32 PrintWindow (includeUi=true)

        private const uint PwRenderFullContent = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
        }

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out BackgroundControl.RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        private static byte[] CaptureWindowPrintWindow(out int width, out int height, out double nonBlackRatio, out string warning)
        {
            width = 0;
            height = 0;
            nonBlackRatio = 0.0;
            warning = "";

            var hwnd = BackgroundControl.FindGameWindowHandle();
            if (hwnd == IntPtr.Zero)
            {
                warning = "window_handle_not_found_fallback_render_texture";
                return null;
            }
            if (IsIconic(hwnd))
            {
                warning = "window_minimized_fallback_render_texture";
                return null;
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                warning = "get_window_rect_failed_fallback_render_texture";
                return null;
            }

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0)
            {
                warning = "window_empty_rect_fallback_render_texture";
                return null;
            }

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr dib = IntPtr.Zero;
            IntPtr oldObj = IntPtr.Zero;
            Texture2D tex = null;
            try
            {
                screenDc = GetDC(hwnd);
                memDc = CreateCompatibleDC(screenDc);
                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                        biWidth = w,
                        biHeight = h, // bottom-up matches Unity Texture2D pixel order!
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };
                IntPtr bits;
                dib = CreateDIBSection(memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero)
                {
                    warning = "create_dib_failed_fallback_render_texture";
                    return null;
                }

                oldObj = SelectObject(memDc, dib);
                var ok = PrintWindow(hwnd, memDc, PwRenderFullContent);
                if (!ok)
                {
                    warning = "print_window_false_fallback_render_texture";
                    return null;
                }

                var raw = new byte[w * h * 4];
                Marshal.Copy(bits, raw, 0, raw.Length);
                var colors = new Color32[w * h];
                for (var i = 0; i < colors.Length; i++)
                {
                    var bIdx = i * 4;
                    colors[i] = new Color32(raw[bIdx + 2], raw[bIdx + 1], raw[bIdx], 255);
                }

                nonBlackRatio = MeasureNonBlack(colors, w, h);
                if (nonBlackRatio < 0.01)
                {
                    warning = "print_window_black_frame_fallback_render_texture";
                    return null;
                }

                tex = new Texture2D(w, h, TextureFormat.RGB24, false);
                tex.SetPixels32(colors);
                tex.Apply();
                var png = ImageConversion.EncodeToPNG(tex);
                if (png == null || png.Length == 0)
                {
                    warning = "encode_png_failed_fallback_render_texture";
                    return null;
                }
                width = w;
                height = h;
                return png;
            }
            catch (Exception ex)
            {
                warning = "print_window_exception_fallback_render_texture:" + ex.Message;
                return null;
            }
            finally
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (memDc != IntPtr.Zero && oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (dib != IntPtr.Zero) DeleteObject(dib);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(hwnd, screenDc);
            }
        }
    }
}
