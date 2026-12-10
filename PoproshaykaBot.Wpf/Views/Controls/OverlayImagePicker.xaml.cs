using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.Views.Controls;

public partial class OverlayImagePicker : UserControl
{
    public static readonly DependencyProperty ChoiceProperty = DependencyProperty.Register(nameof(Choice), typeof(OverlayImageChoice), typeof(OverlayImagePicker),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnChoiceChanged));
    public static readonly DependencyProperty EditorKeyProperty = DependencyProperty.Register(nameof(EditorKey), typeof(object), typeof(OverlayImagePicker), new PropertyMetadata(null, OnEditorChanged));
    private int _revision;
    public OverlayImageChoice? Choice { get => (OverlayImageChoice?)GetValue(ChoiceProperty); set => SetValue(ChoiceProperty, value); }
    public object? EditorKey { get => GetValue(EditorKeyProperty); set => SetValue(EditorKeyProperty, value); }

    public OverlayImagePicker() => InitializeComponent();

    private static void OnEditorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((OverlayImagePicker)d)._revision++;
    private static void OnChoiceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => _ = ((OverlayImagePicker)d).RefreshAsync();
    private async Task RefreshAsync()
    {
        _revision++;
        var choice = Choice;
        Preview.Source = null;
        Pick.Content = choice is null ? "Изображение для OBS…" : "Заменить изображение…";
        Remove.Visibility = choice is null ? Visibility.Collapsed : Visibility.Visible;
        Hint.Text = "В чаты отправляется только текст.";
        if (choice is null) return;
        try
        {
            var thumbnail = await Task.Run(choice.Thumbnail);
            if (Choice != choice) return;
            Preview.Source = thumbnail;
            if (thumbnail is not null) return;
        }
        catch (Exception ex) when (IsImageError(ex)) { /* Keep the editable reference to a missing or damaged file. */ }
        if (Choice == choice) Hint.Text = "Копия изображения недоступна. Выберите файл заново.";
    }

    private async void PickImage(object sender, RoutedEventArgs e)
    {
        var revision = _revision;
        var dialog = new OpenFileDialog { Title = "Изображение только для OBS", Filter = "Изображения PNG и JPEG|*.png;*.jpg;*.jpeg" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        Pick.IsEnabled = false;
        try
        {
            var choice = await Task.Run(() => OverlayImageChoice.Import(dialog.FileName));
            if (IsLoaded && revision == _revision) SetCurrentValue(ChoiceProperty, choice);
        }
        catch (Exception ex) when (IsImageError(ex))
        {
            if (revision == _revision) Hint.Text = ex is InvalidDataException ? ex.Message : "Не удалось прочитать изображение. Выберите другой PNG или JPEG.";
        }
        finally { Pick.IsEnabled = true; }
    }

    private static bool IsImageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException;
    private void RemoveImage(object sender, RoutedEventArgs e) => SetCurrentValue(ChoiceProperty, null);
}
