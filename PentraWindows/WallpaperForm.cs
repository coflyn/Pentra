using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Pentra;

// One monitor's wallpaper window. The Renderer draws into it with Direct3D; this class only hosts the window.
sealed class WallpaperForm : Forms.Form
{
    public event Action? Painted;

    public WallpaperForm(Drawing.Size size)
    {
        FormBorderStyle = Forms.FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = Forms.FormStartPosition.Manual;
        AutoScaleMode = Forms.AutoScaleMode.None;
        // Off-screen until Desktop.Attach moves it behind the icons.
        Location = new Drawing.Point(-32000, -32000);
        Size = size;
        BackColor = Drawing.Color.Black;
        // Direct3D draws every pixel; GDI must not paint over it.
        SetStyle(Forms.ControlStyles.Opaque | Forms.ControlStyles.AllPaintingInWmPaint | Forms.ControlStyles.UserPaint, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnPaint(Forms.PaintEventArgs e) => Painted?.Invoke();
}
