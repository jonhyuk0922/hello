using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MagnifierApp
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MagnifierForm());
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();
    }

    internal sealed class MagnifierForm : Form
    {
        private const int ZoomMinPercent = 80;
        private const int ZoomMaxPercent = 400;
        private const int DefaultZoomPercent = 200;
        private const int ZoomStepPercent = 10;

        private const int FormWidth = 560;
        private const int FormHeight = 440;
        private const int ContentMargin = 8;
        private const int StatusHeight = 26;
        private const int ImageGap = 6;
        private const int WheelStepPixels = 90;
        private const int MaxPanPixels = 2000;

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int VK_CONTROL = 0x11;
        private const int VK_SHIFT = 0x10;
        private const int VK_OEM_PLUS = 0xBB;
        private const int VK_OEM_MINUS = 0xBD;
        private const int VK_ADD = 0x6B;
        private const int VK_SUBTRACT = 0x6D;
        private const int VK_Q = 0x51;

        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private int zoomPercent = DefaultZoomPercent;
        private Point panOffset = Point.Empty;
        private Point lastCursorPosition;

        private Bitmap sourceBitmap;
        private Rectangle sourceRect;

        private Timer updateTimer;
        private IntPtr keyboardHookId;
        private IntPtr mouseHookId;
        private LowLevelKeyboardProc keyboardProc;
        private LowLevelMouseProc mouseProc;

        public MagnifierForm()
        {
            Text = "돋보기";
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(FormWidth, FormHeight);
            BackColor = Color.FromArgb(24, 24, 24);
            Opacity = 0.97;

            Point cursor;
            GetCursorPos(out cursor);
            Location = GetClampedLocation(cursor, ImageCenterOffset);
        }

        private Point ImageCenterOffset
        {
            get
            {
                return new Point(Width / 2, StatusHeight + ImageGap + ImageSize.Height / 2);
            }
        }

        private Size ImageSize
        {
            get
            {
                return new Size(
                    FormWidth - 2 * ContentMargin,
                    FormHeight - StatusHeight - 2 * ContentMargin - ImageGap);
            }
        }

        private Rectangle ImageRect
        {
            get
            {
                return new Rectangle(
                    ContentMargin,
                    StatusHeight + ImageGap,
                    ImageSize.Width,
                    ImageSize.Height);
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT
                cp.ExStyle |= 0x00000008; // WS_EX_LAYERED
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            keyboardProc = KeyboardHookProc;
            mouseProc = MouseHookProc;
            keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, keyboardProc, GetModuleHandle(IntPtr.Zero), 0);
            mouseHookId = SetWindowsHookEx(WH_MOUSE_LL, mouseProc, GetModuleHandle(IntPtr.Zero), 0);

            updateTimer = new Timer();
            updateTimer.Interval = 30;
            updateTimer.Tick += UpdateTimerTick;
            updateTimer.Start();

            Point cursor;
            GetCursorPos(out cursor);
            lastCursorPosition = cursor;
            PositionWindow(lastCursorPosition);
            CaptureSource();
            Invalidate();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (updateTimer != null)
            {
                updateTimer.Stop();
                updateTimer.Dispose();
            }

            if (keyboardHookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(keyboardHookId);
                keyboardHookId = IntPtr.Zero;
            }

            if (mouseHookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(mouseHookId);
                mouseHookId = IntPtr.Zero;
            }

            if (sourceBitmap != null)
            {
                sourceBitmap.Dispose();
                sourceBitmap = null;
            }

            base.OnFormClosed(e);
        }

        private void UpdateTimerTick(object sender, EventArgs e)
        {
            Point cursor;
            GetCursorPos(out cursor);
            if (cursor != lastCursorPosition)
            {
                lastCursorPosition = cursor;
                PositionWindow(cursor);
            }

            CaptureSource();
            Invalidate();
        }

        private void PositionWindow(Point cursor)
        {
            Location = GetClampedLocation(cursor, ImageCenterOffset);
        }

        private Point GetClampedLocation(Point cursor, Point imageCenterOffset)
        {
            Rectangle virtualScreen = GetVirtualScreen();
            int x = cursor.X - imageCenterOffset.X;
            int y = cursor.Y - imageCenterOffset.Y;
            x = Math.Max(virtualScreen.Left, Math.Min(x, virtualScreen.Right - Width));
            y = Math.Max(virtualScreen.Top, Math.Min(y, virtualScreen.Bottom - Height));
            return new Point(x, y);
        }

        private void CaptureSource()
        {
            Point cursor;
            GetCursorPos(out cursor);
            Size imageSize = ImageSize;
            double aspect = (double)imageSize.Width / imageSize.Height;

            int srcW = Math.Max(1, (int)Math.Round(imageSize.Width * 100.0 / zoomPercent));
            int srcH = Math.Max(1, (int)Math.Round(srcW / aspect));

            Rectangle virtualScreen = GetVirtualScreen();
            srcW = Math.Min(srcW, virtualScreen.Width);
            srcH = Math.Min(srcH, virtualScreen.Height);

            int left = cursor.X + panOffset.X - srcW / 2;
            int top = cursor.Y + panOffset.Y - srcH / 2;
            left = Math.Max(virtualScreen.Left, Math.Min(left, virtualScreen.Right - srcW));
            top = Math.Max(virtualScreen.Top, Math.Min(top, virtualScreen.Bottom - srcH));

            sourceRect = new Rectangle(left, top, srcW, srcH);

            if (sourceBitmap == null || sourceBitmap.Width != srcW || sourceBitmap.Height != srcH)
            {
                Bitmap oldBitmap = sourceBitmap;
                sourceBitmap = new Bitmap(srcW, srcH, PixelFormat.Format32bppArgb);
                if (oldBitmap != null)
                {
                    oldBitmap.Dispose();
                }
            }

            using (Graphics g = Graphics.FromImage(sourceBitmap))
            {
                g.CopyFromScreen(sourceRect.X, sourceRect.Y, 0, 0, sourceBitmap.Size);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);

            using (Font font = new Font("Malgun Gothic", 9F))
            {
                Color textColor = Color.FromArgb(220, 220, 220);
                TextRenderer.DrawText(g, zoomPercent + "%", font, new Point(12, 5), textColor);

                string hint = "Ctrl + / Ctrl - 확대·축소   |   Ctrl + Shift + Q 종료";
                Size hintSize = TextRenderer.MeasureText(g, hint, font);
                int hintX = Width - hintSize.Width - 12;
                if (hintX < 12 + 60)
                {
                    hint = "Ctrl +/- 확대·축소   |   Ctrl+Shift+Q 종료";
                    hintSize = TextRenderer.MeasureText(g, hint, font);
                    hintX = Width - hintSize.Width - 12;
                }
                TextRenderer.DrawText(g, hint, font, new Point(hintX, 5), textColor);
            }

            Rectangle imageRect = ImageRect;
            if (sourceBitmap != null)
            {
                g.DrawImage(
                    sourceBitmap,
                    imageRect,
                    new Rectangle(0, 0, sourceBitmap.Width, sourceBitmap.Height),
                    GraphicsUnit.Pixel);
            }
            else
            {
                using (Brush brush = new SolidBrush(Color.FromArgb(40, 40, 40)))
                {
                    g.FillRectangle(brush, imageRect);
                }
            }

            using (Pen pen = new Pen(Color.FromArgb(120, 120, 120)))
            {
                g.DrawRectangle(pen, imageRect.X, imageRect.Y, imageRect.Width - 1, imageRect.Height - 1);
            }

            Point center = new Point(
                imageRect.X + imageRect.Width / 2,
                imageRect.Y + imageRect.Height / 2);

            using (Pen crossPen = new Pen(Color.FromArgb(180, 255, 120), 2))
            {
                g.DrawLine(crossPen, center.X - 8, center.Y, center.X + 8, center.Y);
                g.DrawLine(crossPen, center.X, center.Y - 8, center.X, center.Y + 8);
            }

            if (sourceBitmap != null)
            {
                double scaleX = (double)imageRect.Width / sourceBitmap.Width;
                double scaleY = (double)imageRect.Height / sourceBitmap.Height;
                float cursorX = (float)(imageRect.X + (lastCursorPosition.X - sourceRect.X) * scaleX);
                float cursorY = (float)(imageRect.Y + (lastCursorPosition.Y - sourceRect.Y) * scaleY);

                if (cursorX >= imageRect.X && cursorX <= imageRect.Right &&
                    cursorY >= imageRect.Y && cursorY <= imageRect.Bottom)
                {
                    using (Brush fillBrush = new SolidBrush(Color.FromArgb(90, 0, 200, 255)))
                    using (Pen ringPen = new Pen(Color.White, 2))
                    {
                        g.FillEllipse(fillBrush, cursorX - 7, cursorY - 7, 14, 14);
                        g.DrawEllipse(ringPen, cursorX - 7, cursorY - 7, 14, 14);
                    }
                }
            }
        }

        private int KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int message = wParam.ToInt32();
                if (message == WM_KEYDOWN || message == WM_SYSKEYDOWN)
                {
                    KBDLLHOOKSTRUCT data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    int vk = (int)data.vkCode;
                    bool ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;

                    if (ctrl && (vk == VK_OEM_PLUS || vk == VK_ADD))
                    {
                        ChangeZoom(ZoomStepPercent);
                        return 1;
                    }

                    if (ctrl && (vk == VK_OEM_MINUS || vk == VK_SUBTRACT))
                    {
                        ChangeZoom(-ZoomStepPercent);
                        return 1;
                    }

                    if (ctrl && vk == VK_Q && (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0)
                    {
                        BeginInvoke(new Action(Close));
                        return 1;
                    }
                }
            }

            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private int MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam.ToInt32() == WM_MOUSEWHEEL && zoomPercent > 100)
            {
                MSLLHOOKSTRUCT data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                int delta = (int)(short)(data.mouseData >> 16);
                if (delta != 0)
                {
                    int steps = delta / 120;
                    panOffset.Y -= steps * WheelStepPixels;
                    panOffset.Y = Math.Max(-MaxPanPixels, Math.Min(MaxPanPixels, panOffset.Y));
                    Invalidate();
                    return 1;
                }
            }

            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private void ChangeZoom(int delta)
        {
            int newZoom = Math.Max(ZoomMinPercent, Math.Min(ZoomMaxPercent, zoomPercent + delta));
            if (newZoom == zoomPercent)
            {
                return;
            }

            zoomPercent = newZoom;
            Invalidate();
        }

        private delegate int LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        private delegate int LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern int CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(IntPtr lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point lpPoint);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        private static Rectangle GetVirtualScreen()
        {
            return new Rectangle(
                GetSystemMetrics(SM_XVIRTUALSCREEN),
                GetSystemMetrics(SM_YVIRTUALSCREEN),
                GetSystemMetrics(SM_CXVIRTUALSCREEN),
                GetSystemMetrics(SM_CYVIRTUALSCREEN));
        }
    }
}
