using Microsoft.Win32;
using SIQuester.ViewModel;
using SIQuester.ViewModel.Contracts;
using SIQuester.ViewModel.Helpers;
using SIQuester.ViewModel.PlatformSpecific;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SIQuester.Behaviors;

/// <summary>
/// Right-click menu "Save as…" on a picture, sound, video or the pack logo: saves the file from the pack
/// to a folder the user picks. The media comes from the element's DataContext
/// (<see cref="ContentItemViewModel" /> or <see cref="PackageViewModel" /> for the logo).
/// Usage: <c>lb:MediaExport.IsEnabled="True"</c>.
/// </summary>
public static class MediaExport
{
    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(MediaExport), new PropertyMetadata(false, OnIsEnabledChanged));

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element || e.NewValue is not true)
        {
            return;
        }

        var save = new MenuItem
        {
            Header = UiText.MediaSaveAs,
            Icon = new TextBlock { Text = "", FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") },
        };

        save.Click += (_, _) => Save(element.DataContext);

        var menu = new ContextMenu();
        menu.Items.Add(save);

        // Only when there is a file to save (not for an external link or an empty logo)
        menu.Opened += async (_, _) =>
        {
            var context = element.DataContext;
            save.IsEnabled = TryGetMedia(context, out _, out _);

            // Audio and video are loaded only when needed: on the first click the file may not be ready yet
            if (!save.IsEnabled && context is ContentItemViewModel { Model.IsRef: true } item)
            {
                try
                {
                    await item.LoadMediaAsync();
                }
                catch
                {
                    return; // the error is shown by the editor itself
                }

                save.IsEnabled = TryGetMedia(context, out _, out _);
            }
        };

        element.ContextMenu = menu;
    }

    private static bool TryGetMedia(object? context, out IMedia? media, out string fileName)
    {
        media = null;
        fileName = "";

        switch (context)
        {
            case ContentItemViewModel item when item.Model.IsRef:
                media = item.MediaSource;
                fileName = item.Model.Value;
                break;

            case PackageViewModel package when package.Logo != null:
                media = package.Logo;
                fileName = package.Model.Logo?.TrimStart('@') ?? "";
                break;
        }

        return media != null && (media.GetStream != null || File.Exists(media.Uri));
    }

    private static void Save(object? context)
    {
        if (!TryGetMedia(context, out var media, out var fileName) || media == null)
        {
            return;
        }

        try
        {
            // The name in the pack may have no extension or a wrong one: take the real format from the file contents
            byte[] header;

            using (var probe = OpenMedia(media))
            {
                header = MediaFileFormat.ReadHeader(probe);
            }

            var suggestedName = MediaFileFormat.MakeSaveFileName(fileName, header, out var extension);

            var dialog = new SaveFileDialog
            {
                Title = UiText.MediaSaveAs,
                FileName = suggestedName,
                DefaultExt = extension,
                AddExtension = true,
                Filter = string.IsNullOrEmpty(extension)
                    ? UiText.MediaAllFiles + "|*.*"
                    : $"{extension.TrimStart('.').ToUpperInvariant()} (*{extension})|*{extension}|{UiText.MediaAllFiles}|*.*",
            };

            if (dialog.ShowDialog(Application.Current.MainWindow) != true)
            {
                return;
            }

            var targetPath = dialog.FileName;

            // "All files" lets the user type a name without an extension: the file would not open anywhere
            if (extension.Length > 0 && Path.GetExtension(targetPath).Length == 0)
            {
                targetPath += extension;
            }

            using var source = OpenMedia(media);
            using var target = File.Create(targetPath);
            source.CopyTo(target);
        }
        catch (Exception exc)
        {
            PlatformManager.Instance.ShowExclamationMessage($"{UiText.MediaSaveError}: {exc.Message}");
        }
    }

    private static Stream OpenMedia(IMedia media) =>
        media.GetStream != null ? media.GetStream().Stream : File.OpenRead(media.Uri);
}
