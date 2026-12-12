using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Wayfarer.Core.Config;
using Wayfarer.Windows;

namespace Wayfarer.App;

public partial class PairDialog : Window
{
    readonly WayfarerService _service;
    readonly SyncPairConfig? _existing;
    bool _nameEdited;
    bool _settingName;

    public PairDialog(WayfarerService service, SyncPairConfig? existing)
    {
        _service = service;
        _existing = existing;
        InitializeComponent();
        SourceInitialized += (_, _) => Theme.ApplyTitleBar(this);
        if (existing is null) return;

        Title = "Folder settings";
        Heading.Text = "Folder settings";
        SubHeading.Text = "The folder, account and container of an existing pair are fixed. To change them, remove the folder and add it again.";
        SaveButton.Content = "Save";
        _nameEdited = true;
        NameBox.Text = existing.Name;
        FolderBox.Text = existing.LocalPath;
        AccountBox.Text = existing.AccountName;
        ContainerBox.Text = existing.Container;
        PrefixBox.Text = existing.Prefix;
        OnDemandRadio.IsChecked = existing.Mode == SyncMode.OnDemand;
        FullCopyRadio.IsChecked = existing.Mode == SyncMode.FullCopy;
        KeyLabel.Text = "Account key (leave empty to keep the current key)";
        foreach (var control in new Control[] { FolderBox, BrowseButton, AccountBox, ContainerBox, PrefixBox, OnDemandRadio, FullCopyRadio })
            control.IsEnabled = false;
        NoteText.Visibility = Visibility.Collapsed;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the folder to keep in sync", Multiselect = false };
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    void FolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_nameEdited) return;
        _settingName = true;
        try { NameBox.Text = Path.GetFileName(FolderBox.Text.TrimEnd('\\', '/')); }
        catch { }
        _settingName = false;
    }

    void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_settingName) _nameEdited = true;
    }

    void ShowError(string? message)
    {
        ErrorText.Text = message ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        var key = KeyBox.Password.Trim();
        var name = NameBox.Text.Trim();
        if (name.Length == 0) { ShowError("Give the folder a name."); return; }
        if (name.Contains('!')) { ShowError("The name cannot contain an exclamation mark."); return; }

        SaveButton.IsEnabled = false;
        var label = SaveButton.Content;
        SaveButton.Content = "Checking";
        try
        {
            if (_existing is not null)
            {
                if (key.Length > 0)
                {
                    var check = await _service.TestAsync(_existing, key);
                    if (check.Problem is not null) { ShowError(check.Problem); return; }
                }
                await _service.UpdatePairAsync(_existing.Id, p => p.Name = name, key.Length > 0 ? key : null);
                DialogResult = true;
                return;
            }

            if (key.Length == 0) { ShowError("Paste the account key."); return; }
            var pair = new SyncPairConfig
            {
                Name = name,
                LocalPath = FolderBox.Text.Trim().Trim('"'),
                AccountName = AccountBox.Text.Trim().ToLowerInvariant(),
                Container = ContainerBox.Text.Trim().ToLowerInvariant(),
                Prefix = PrefixBox.Text.Trim().Replace('\\', '/').Trim('/'),
                Mode = FullCopyRadio.IsChecked == true ? SyncMode.FullCopy : SyncMode.OnDemand,
            };
            var result = await _service.TestAsync(pair, key);
            if (result.ContainerMissing)
            {
                var create = MessageBox.Show(this,
                    $"The container \"{pair.Container}\" does not exist in {pair.AccountName} yet.\n\nCreate it now?",
                    "Wayfarer", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (create != MessageBoxResult.OK) { ShowError(result.Problem); return; }
                await _service.CreateContainerAsync(pair, key);
                result = await _service.TestAsync(pair, key);
            }
            if (result.Problem is not null) { ShowError(result.Problem); return; }
            await _service.AddPairAsync(pair, key);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            App.Log("Save pair: " + ex);
            ShowError(ex.Message);
        }
        finally
        {
            SaveButton.Content = label;
            SaveButton.IsEnabled = true;
        }
    }
}
