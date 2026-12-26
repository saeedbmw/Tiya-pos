namespace TiyaPos.RelayAgent.Services;

/// <summary>Visible local notice while a manager is viewing the shop display.</summary>
internal static class ScreenViewIndicator
{
    private static readonly object Gate = new();
    private static Thread? _thread;
    private static System.Windows.Forms.Form? _form;

    public static void Show()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TIYA_REMOTE_VIEW_INDICATOR"), "0", StringComparison.Ordinal)) return;
        Thread thread;
        lock (Gate)
        {
            if (_thread is { IsAlive: true }) return;
            thread = new Thread(RunIndicator) { IsBackground = true, Name = "TIYA-RemoteView-Indicator" };
            thread.SetApartmentState(ApartmentState.STA);
            _thread = thread;
        }
        thread.Start();
    }

    private static void RunIndicator()
    {
        var area = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1024, 768);
        var form = new System.Windows.Forms.Form
        {
            Text = "TIYA POS · مشاهده از راه دور",
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedToolWindow,
            StartPosition = System.Windows.Forms.FormStartPosition.Manual,
            TopMost = true,
            ShowInTaskbar = false,
            Size = new System.Drawing.Size(290, 58),
            Location = new System.Drawing.Point(Math.Max(0, area.Right - 310), 20),
            BackColor = System.Drawing.Color.FromArgb(45, 35, 43),
            ForeColor = System.Drawing.Color.White
        };
        form.Controls.Add(new System.Windows.Forms.Label
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
            Text = "● مدیر در حال مشاهده صفحه فروشگاه است",
            ForeColor = System.Drawing.Color.White,
            Font = new System.Drawing.Font("Segoe UI", 9, System.Drawing.FontStyle.Bold)
        });
        lock (Gate) _form = form;
        form.FormClosed += (_, _) => { lock (Gate) { _form = null; _thread = null; } };
        System.Windows.Forms.Application.Run(form);
    }

    public static void Hide()
    {
        lock (Gate)
        {
            if (_form is { IsDisposed: false } form)
            {
                try { form.BeginInvoke((Action)(() => form.Close())); } catch (InvalidOperationException) { }
            }
        }
    }
}
