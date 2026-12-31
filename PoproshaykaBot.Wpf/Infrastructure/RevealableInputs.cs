using System.Windows;
using System.Windows.Media;
using KeepShell.Views.Controls;

namespace PoproshaykaBot.Wpf.Infrastructure;

internal static class RevealableInputs
{
    // PageHost сохраняет и невидимые вкладки, поэтому проверяем всё уже созданное дерево.
    public static void MaskAll(DependencyObject root)
    {
        if (root is RevealableTextBox field)
        {
            field.SetCurrentValue(RevealableTextBox.IsRevealedProperty, false);
            return;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            MaskAll(VisualTreeHelper.GetChild(root, i));
        }
    }
}
