using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NexoraAI.ComputerUse;

/// <summary>
/// Puntero del agente: una flecha con etiqueta que se dibuja encima de todo y muestra dónde va a actuar. No recibe
/// clics ni foco, y es independiente del cursor del usuario. La punta coincide exactamente con el píxel de destino.
/// </summary>
internal sealed class AgentPointer
{
    private readonly object _start = new();
    private Overlay? _overlay;

    /// <summary>Desplaza el puntero con suavidad hasta el punto indicado.</summary>
    public async Task MoveAsync(Point destination, CancellationToken token)
    {
        var overlay = Get();
        var from = overlay.Tip ?? new Point(destination.X - 160, destination.Y - 90);
        var distance = Math.Sqrt(Math.Pow(destination.X - from.X, 2) + Math.Pow(destination.Y - from.Y, 2));
        var steps = Math.Clamp((int)(distance / 35), 4, 22);
        for (var i = 1; i <= steps; i++)
        {
            var t = 1 - Math.Pow(1 - i / (double)steps, 3); // frena al llegar
            overlay.Place(new Point(from.X + (int)Math.Round((destination.X - from.X) * t), from.Y + (int)Math.Round((destination.Y - from.Y) * t)), pressed: false);
            await Task.Delay(12, token);
        }
        overlay.Place(destination, pressed: false);
    }

    public void Place(Point point, bool pressed) => Get().Place(point, pressed);
    public void Hide() { lock (_start) _overlay?.Conceal(); }
    public Point? Tip { get { lock (_start) return _overlay?.Tip; } }

    private Overlay Get()
    {
        lock (_start)
        {
            if (_overlay is not null) return _overlay;
            using var ready = new ManualResetEventSlim();
            Overlay? created = null;
            var thread = new Thread(() =>
            {
                created = new Overlay();
                _ = created.Handle;
                ready.Set();
                Application.Run();
            }) { IsBackground = true, Name = "Puntero de Nexora" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
            return _overlay = created!;
        }
    }

    private sealed class Overlay : Form
    {
        private readonly System.Windows.Forms.Timer _idle = new() { Interval = 20_000 };
        private readonly Bitmap _normal, _pressed;
        private readonly int _margin;
        public Point? Tip { get; private set; }

        public Overlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            var scale = GetDpiForSystem() / 96f;
            _margin = (int)Math.Ceiling(16 * scale);
            _normal = Draw(scale, _margin, pressed: false);
            _pressed = Draw(scale, _margin, pressed: true);
            _idle.Tick += (_, _) => Conceal();
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                // LAYERED | TRANSPARENT (deja pasar los clics) | TOOLWINDOW | TOPMOST | NOACTIVATE
                parameters.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x08000000;
                return parameters;
            }
        }

        public void Place(Point tip, bool pressed) => Invoke(() =>
        {
            Tip = tip;
            _idle.Stop();
            _idle.Start();
            Render(pressed ? _pressed : _normal, new Point(tip.X - _margin, tip.Y - _margin));
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040); // encima de todo, sin activar
        });

        public void Conceal()
        {
            if (InvokeRequired) { Invoke(Conceal); return; }
            _idle.Stop();
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0080);
        }

        private static Bitmap Draw(float scale, int margin, bool pressed)
        {
            var bitmap = new Bitmap((int)(110 * scale) + margin, (int)(56 * scale) + margin, PixelFormat.Format32bppPArgb);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.TranslateTransform(margin, margin);
            graphics.ScaleTransform(scale, scale);
            var accent = Color.FromArgb(38, 139, 210);
            if (pressed)
            {
                using var ring = new Pen(Color.FromArgb(220, 203, 75, 22), 3);
                graphics.DrawEllipse(ring, -12, -12, 24, 24);
            }
            PointF[] arrow = [new(0, 0), new(0, 21), new(5.2f, 16.4f), new(8.6f, 24), new(12, 22.5f), new(8.7f, 15), new(15.5f, 14.6f)];
            using (var fill = new SolidBrush(accent)) graphics.FillPolygon(fill, arrow);
            using (var edge = new Pen(Color.White, 1.4f) { LineJoin = LineJoin.Round }) graphics.DrawPolygon(edge, arrow);
            using var font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel);
            var size = graphics.MeasureString("Nexora", font);
            var tag = new RectangleF(17, 23, size.Width + 8, size.Height + 3);
            using (var back = new SolidBrush(accent)) graphics.FillRectangle(back, tag);
            graphics.DrawString("Nexora", font, Brushes.White, tag.X + 4, tag.Y + 1.5f);
            return bitmap;
        }

        private void Render(Bitmap image, Point position)
        {
            var screen = GetDC(IntPtr.Zero);
            var memory = CreateCompatibleDC(screen);
            var handle = image.GetHbitmap(Color.FromArgb(0));
            var previous = SelectObject(memory, handle);
            try
            {
                var size = image.Size;
                var origin = Point.Empty;
                var blend = new Blend { Alpha = 255, Format = 1 };
                UpdateLayeredWindow(Handle, screen, ref position, ref size, memory, ref origin, 0, ref blend, 2);
            }
            finally
            {
                SelectObject(memory, previous);
                DeleteObject(handle);
                DeleteDC(memory);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Blend { public byte Operation, Flags, Alpha, Format; }

        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr context);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr context);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr context);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr context, IntPtr item);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref Point position, ref Size size, IntPtr source, ref Point origin, int key, ref Blend blend, int flags);
    }
}
