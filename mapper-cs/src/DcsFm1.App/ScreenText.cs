using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DcsFm1.App;

/// <summary>Text that ends up on the FM-1 screen: its fonts hold ASCII only, so keep the IME off and drop the rest.</summary>
internal static class ScreenText
{
    public static void AsciiOnly(TextBox box)
    {
        InputMethod.SetIsInputMethodEnabled(box, false);
        box.TextChanged += (_, _) =>                                    // pasted text
        {
            string clean = new(box.Text.Where(c => c is >= ' ' and <= '~').ToArray());
            if (clean == box.Text) return;
            int caret = Math.Max(0, box.CaretIndex - (box.Text.Length - clean.Length));
            box.Text = clean;
            box.CaretIndex = Math.Min(caret, clean.Length);
        };
    }
}
