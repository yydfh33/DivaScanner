using System.Drawing;
using System.Windows.Forms;

namespace DivaScanner.WinForms;

/// <param name="Mono">
/// Drawn in a fixed-width font. File names, paths and numbers line up down the list that way,
/// which is what makes a few hundred of them scannable rather than a wall.
/// </param>
public readonly record struct RowSegment(string Text, Color? Color, bool Chip = false,
    bool Highlight = false, bool Mono = false);

/// <summary>
/// Draws one tree row as coloured pieces rather than one colour.
///
/// A TreeNode has a single ForeColor, so a row that has something to say about each half of it --
/// "this mod is switched off, that one is not" -- cannot say it with colour alone. Owner-drawing
/// the text lifts that limit, and both trees use this so the two never drift apart.
/// </summary>
public static class RowPainter
{
    public static readonly Color Disabled = Color.FromArgb(0x80, 0x80, 0x80);
    private static readonly Color ChipBack = Color.FromArgb(0x1B, 0x6E, 0x2F);
    private static readonly Color HighlightBack = Color.FromArgb(0xFF, 0xE0, 0x6E);

    /// <summary>
    /// Lay the pieces out left to right in their own colours. NoPadding keeps the widths
    /// addable, so nothing drifts as markers are added; the last piece to reach the right edge
    /// is clipped with an ellipsis rather than spilling into whatever follows the text.
    /// </summary>
    public static void Draw(Graphics g, List<RowSegment> segments, Font font, Font mono,
        Rectangle bounds, Color fore, bool selected)
    {
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                                      | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        int x = bounds.Left;
        foreach (var segment in segments)
        {
            if (x >= bounds.Right || string.IsNullOrEmpty(segment.Text)) continue;

            // A path or a number is drawn fixed-width so the ones above and below line up.
            var face = segment.Mono ? mono : font;
            var size = TextRenderer.MeasureText(g, segment.Text, face,
                new Size(int.MaxValue, bounds.Height), flags);
            var width = Math.Min(size.Width, bounds.Right - x);
            var rect = new Rectangle(x, bounds.Top, width, bounds.Height);

            if (segment.Chip && !selected)
            {
                // A filled badge, not another bracketed word: protection is the one marker the
                // user sets, and it should not read like the observed ones.
                var pad = 2;
                var chip = new Rectangle(x, bounds.Top + 2, Math.Min(size.Width + pad * 2, bounds.Right - x),
                                         Math.Max(1, bounds.Height - 4));
                using (var back = new SolidBrush(ChipBack))
                    g.FillRectangle(back, chip);
                TextRenderer.DrawText(g, segment.Text, face,
                    new Rectangle(chip.Left + pad, bounds.Top, Math.Max(0, chip.Width - pad), bounds.Height),
                    Color.White, flags);
                x += chip.Width;
                continue;
            }

            // The part a name search matched, marked the way find-in-page marks it.
            if (segment.Highlight && !selected)
                using (var mark = new SolidBrush(HighlightBack))
                    g.FillRectangle(mark, new Rectangle(x, bounds.Top + 1, width, Math.Max(1, bounds.Height - 2)));

            var color = selected ? SystemColors.HighlightText : segment.Color ?? fore;
            TextRenderer.DrawText(g, segment.Text, face, rect, color,
                width < size.Width ? flags | TextFormatFlags.EndEllipsis : flags);
            x += size.Width;
        }
    }
}
