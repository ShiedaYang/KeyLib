using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

internal static class BackupFileRow
{
    internal const int RowHeight = 66;

    internal static Control Create(string label, string path, int top, int width, Action change)
    {
        var row = new SoftInputFrame
        {
            Bounds = new Rectangle(0, top, width, RowHeight), FillColor = Theme.Surface,
            AccessibleRole = AccessibleRole.Grouping, AccessibleName = label, AccessibleDescription = path
        };
        var filename = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(filename);
        int[] letters = System.Globalization.StringInfo.ParseCombiningCharacters(stem);
        // Reserve the timestamp and file type at the right when the full name cannot fit.
        int split = letters.Length > 6 ? letters[letters.Length - 6] : stem.Length;
        var directory = Path.GetDirectoryName(path);
        var full = new SoftTextBox
        {
            BorderStyle = BorderStyle.None, ReadOnly = true, TabStop = false,
            BackColor = Theme.Surface, ForeColor = Theme.Ink, Font = Theme.Body,
            Text = path, Visible = false, AccessibleName = label,
            Bounds = new Rectangle(54, 23, width - (change == null ? 70 : 152), 22)
        };
        row.Controls.Add(full);
        if (change != null)
        {
            var button = new SoftButton("更改") { Bounds = new Rectangle(width - 84, 15, 72, 36) };
            button.Click += delegate { change(); };
            row.Controls.Add(button);
        }

        row.Paint += delegate(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            float scale = row.Height / (float)RowHeight;
            DrawFolder(g, scale);
            if (full.Visible) return;
            var nameBounds = new Rectangle(full.Left, (int)(10 * scale), full.Width, (int)(22 * scale));
            var folderBounds = new Rectangle(full.Left, (int)(34 * scale), full.Width, (int)(21 * scale));
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            string file = filename;
            if (TextRenderer.MeasureText(g, filename, Theme.BodyBold, Size.Empty, flags).Width > nameBounds.Width)
            {
                string tail = filename.Substring(split);
                int tailWidth = TextRenderer.MeasureText(g, tail, Theme.BodyBold, Size.Empty, flags).Width;
                if (split > 0 && tailWidth > 0 && tailWidth < nameBounds.Width / 2)
                {
                    nameBounds.Width -= tailWidth;
                    TextRenderer.DrawText(g, tail, Theme.BodyBold,
                        new Rectangle(nameBounds.Right, nameBounds.Top, tailWidth, nameBounds.Height), Theme.Ink, flags);
                    file = filename.Substring(0, split);
                }
            }
            TextRenderer.DrawText(g, file, Theme.BodyBold, nameBounds, Theme.Ink, flags | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, directory, Theme.Body, folderBounds, Theme.Muted,
                flags | TextFormatFlags.PathEllipsis | TextFormatFlags.EndEllipsis);
        };
        row.MouseMove += delegate(object sender, MouseEventArgs e)
        {
            row.Cursor = e.X >= full.Left && e.X < full.Right ? Cursors.IBeam : Cursors.Default;
        };
        row.MouseDown += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.X < full.Left || e.X >= full.Right) return;
            full.Visible = true;
            full.Focus();
            full.SelectAll();
            row.Invalidate();
        };
        full.LostFocus += delegate { full.Visible = false; row.Invalidate(); };
        return row;
    }

    private static void DrawFolder(Graphics graphics, float scale)
    {
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.ScaleTransform(scale, scale);
        graphics.TranslateTransform(14, 20);
        using (var back = new SolidBrush(Theme.AccentPressed))
        using (var front = new SolidBrush(Theme.Accent))
        using (var tab = new GraphicsPath())
        using (var face = Theme.Rounded(new RectangleF(0, 6, 28, 18), 3))
        {
            tab.AddArc(0, 2, 6, 6, 180, 90);
            tab.AddLine(10, 2, 14, 5);
            tab.AddLine(25, 5, 25, 13);
            tab.AddLine(25, 13, 0, 13);
            tab.CloseFigure();
            graphics.FillPath(back, tab);
            graphics.FillPath(front, face);
            graphics.FillEllipse(Brushes.White, 11.7f, 11, 4.6f, 4.6f);
            graphics.FillRectangle(Brushes.White, 13, 14, 2, 4.5f);
        }
        graphics.Restore(state);
    }
}
