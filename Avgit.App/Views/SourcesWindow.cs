using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avgit.App.Services;
using Avgit.App.ViewModels;

namespace Avgit.App.Views;

/// <summary>Manages SSH and WSL source profiles. Secrets are never stored here.</summary>
public sealed class SourcesWindow : Window
{
    private static readonly string[] AuthValues = ["config", "key", "certificate", "password", "agent"];

    private readonly AppSettingsService _settings;
    private readonly MainWindowViewModel _vm;
    private readonly ObservableCollection<ConnectionSetting> _items;
    private readonly ListBox _list = new();
    private readonly TextBox _name = new();
    private readonly ComboBox _kind = new()
    {
        ItemsSource = new[] { Strings.Sources_KindSsh, Strings.Sources_KindWsl },
        SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBox _target = new();
    private readonly TextBox _user = new();
    private readonly TextBox _port = new();
    private readonly TextBox _git = new();
    private readonly TextBox _defaultDirectory = new();
    private readonly ComboBox _auth = new()
    {
        ItemsSource = new[]
        {
            Strings.Sources_AuthConfig,
            Strings.Sources_AuthKey,
            Strings.Sources_AuthCertificate,
            Strings.Sources_AuthPassword,
            Strings.Sources_AuthAgent
        },
        SelectedIndex = 0,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly CheckBox _useConfig = new() { Content = Strings.Sources_UseConfig, IsChecked = true };
    private readonly TextBox _keyPath = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _certPath = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Button _keyBrowse = new() { Content = Strings.Sources_Browse };
    private readonly Button _certBrowse = new() { Content = Strings.Sources_Browse };
    private readonly TextBlock _status = new()
    {
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.Parse("#D4D4D4")),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _secretNote = new()
    {
        Text = Strings.Sources_SecretNote,
        FontSize = 10,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.Parse("#A0A0A0")),
        Margin = new Thickness(0, 4, 0, 0)
    };
    private readonly TextBlock _wslNote = new()
    {
        Text = Strings.Sources_WslNoAuth,
        FontSize = 10,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.Parse("#A0A0A0")),
        Margin = new Thickness(0, 4, 0, 0)
    };
    private bool _loading;
    private ConnectionSetting? _selected;

    public SourcesWindow(AppSettingsService settings, MainWindowViewModel vm)
    {
        _settings = settings;
        _vm = vm;
        _items = new ObservableCollection<ConnectionSetting>(_settings.Settings.Connections.Select(c => c.Clone()));
        Title = Strings.Sources_Title;
        Width = 860;
        Height = 690;
        MinWidth = 760;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#252526"));

        _list.ItemsSource = _items;
        _list.SelectionChanged += (_, _) => OnSelectionChanged();
        _kind.SelectionChanged += (_, _) => UpdateFieldAvailability();
        _auth.SelectionChanged += (_, _) => UpdateFieldAvailability();
        _keyBrowse.Click += async (_, _) =>
        {
            var dialogs = new DialogService { Owner = this };
            var file = await dialogs.PickFileAsync(Strings.Sources_PrivateKey);
            if (file is not null)
            {
                _keyPath.Text = file;
            }
        };
        _certBrowse.Click += async (_, _) =>
        {
            var dialogs = new DialogService { Owner = this };
            var file = await dialogs.PickFileAsync(Strings.Sources_Certificate);
            if (file is not null)
            {
                _certPath.Text = file;
            }
        };

        var addSsh = new Button { Content = Strings.Sources_AddSsh };
        addSsh.Click += (_, _) => AddConnection("ssh");
        var addWsl = new Button { Content = Strings.Sources_AddWsl };
        addWsl.Click += (_, _) => AddConnection("wsl");
        var remove = new Button { Content = Strings.Sources_Remove };
        remove.Click += (_, _) => RemoveSelected();

        var leftButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        leftButtons.Children.Add(addSsh);
        leftButtons.Children.Add(addWsl);
        leftButtons.Children.Add(remove);
        var left = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
        var leftHeader = new TextBlock
        {
            Text = Strings.Sources_Connections,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        DockPanel.SetDock(leftHeader, Dock.Top);
        DockPanel.SetDock(leftButtons, Dock.Bottom);
        left.Children.Add(leftHeader);
        left.Children.Add(leftButtons);
        left.Children.Add(_list);

        var form = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("150,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
            RowSpacing = 7,
            ColumnSpacing = 8
        };
        var row = 0;
        AddRow(form, row++, Strings.Sources_Name, _name);
        AddRow(form, row++, Strings.Sources_Kind, _kind);
        AddRow(form, row++, Strings.Sources_Target, _target);
        AddRow(form, row++, Strings.Sources_User, _user);
        AddRow(form, row++, Strings.Sources_Port, _port);
        AddRow(form, row++, Strings.Sources_GitExecutable, _git);
        AddRow(form, row++, Strings.Sources_DefaultDirectory, _defaultDirectory);
        AddRow(form, row++, Strings.Sources_Auth, _auth);
        AddRow(form, row++, string.Empty, _useConfig);
        AddRow(form, row++, Strings.Sources_PrivateKey, PathRow(_keyPath, _keyBrowse));
        AddRow(form, row++, Strings.Sources_Certificate, PathRow(_certPath, _certBrowse));
        Grid.SetRow(_secretNote, row);
        Grid.SetColumn(_secretNote, 1);
        form.Children.Add(_secretNote);
        row++;
        Grid.SetRow(_wslNote, row);
        Grid.SetColumn(_wslNote, 1);
        form.Children.Add(_wslNote);

        var test = new Button { Content = Strings.Sources_Test };
        test.Click += async (_, _) => await TestAsync();
        var save = new Button { Content = Strings.Sources_Save, Classes = { "accent" }, IsDefault = true };
        save.Click += (_, _) => Save();
        var close = new Button { Content = Strings.Sources_Close, IsCancel = true };
        close.Click += (_, _) => Close();
        var rightButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        rightButtons.Children.Add(close);
        rightButtons.Children.Add(save);
        var actionRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 8, 0, 0) };
        actionRow.Children.Add(test);
        Grid.SetColumn(rightButtons, 2);
        actionRow.Children.Add(rightButtons);

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*"),
            RowDefinitions = new RowDefinitions("*,Auto,Auto"),
            Margin = new Thickness(16)
        };
        content.Children.Add(left);
        var formScroll = new ScrollViewer
        {
            Content = form,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(formScroll, 1);
        content.Children.Add(formScroll);
        Grid.SetRow(_status, 1);
        Grid.SetColumnSpan(_status, 2);
        _status.Margin = new Thickness(0, 10, 0, 0);
        content.Children.Add(_status);
        Grid.SetRow(actionRow, 2);
        Grid.SetColumnSpan(actionRow, 2);
        content.Children.Add(actionRow);
        Content = content;

        if (_items.Count > 0)
        {
            _list.SelectedIndex = 0;
        }
        else
        {
            UpdateFieldAvailability();
        }
    }

    private static Control PathRow(TextBox box, Button browse)
    {
        browse.Height = 32;
        browse.MinWidth = 88;
        browse.Padding = new Thickness(12, 4);
        browse.Margin = new Thickness(6, 0, 0, 0);
        browse.VerticalAlignment = VerticalAlignment.Center;
        box.Height = 32;
        var panel = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        panel.Children.Add(browse);
        panel.Children.Add(box);
        return panel;
    }

    private static void AddRow(Grid grid, int row, string label, Control control)
    {
        if (label.Length > 0)
        {
            var text = new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.White,
                FontSize = 12
            };
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);
        }

        Grid.SetRow(control, row);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
    }

    private void OnSelectionChanged()
    {
        if (_loading)
        {
            return;
        }

        if (_selected is not null)
        {
            ApplyEditorTo(_selected);
        }

        _selected = _list.SelectedItem as ConnectionSetting;
        _loading = true;
        if (_selected is not null)
        {
            LoadEditorFrom(_selected);
        }
        else
        {
            ClearEditor();
        }

        _loading = false;
        UpdateFieldAvailability();
    }

    private void LoadEditorFrom(ConnectionSetting connection)
    {
        _name.Text = connection.Name;
        _kind.SelectedIndex = connection.IsWsl ? 1 : 0;
        _target.Text = connection.Target;
        _user.Text = connection.User;
        _port.Text = connection.Port > 0 ? connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        _git.Text = connection.GitExecutable;
        _defaultDirectory.Text = connection.DefaultDirectory;
        _auth.SelectedIndex = Math.Max(0, Array.IndexOf(AuthValues, connection.AuthMethod));
        _useConfig.IsChecked = connection.UseSshConfig;
        _keyPath.Text = connection.PrivateKeyPath;
        _certPath.Text = connection.CertificatePath;
    }

    private void ClearEditor()
    {
        _name.Text = string.Empty;
        _kind.SelectedIndex = 0;
        _target.Text = string.Empty;
        _user.Text = string.Empty;
        _port.Text = string.Empty;
        _git.Text = string.Empty;
        _defaultDirectory.Text = "~";
        _auth.SelectedIndex = 0;
        _useConfig.IsChecked = true;
        _keyPath.Text = string.Empty;
        _certPath.Text = string.Empty;
    }

    private bool ApplyEditorTo(ConnectionSetting connection)
    {
        connection.Name = _name.Text?.Trim() ?? string.Empty;
        connection.Kind = _kind.SelectedIndex == 1 ? "wsl" : "ssh";
        connection.Target = _target.Text?.Trim() ?? string.Empty;
        connection.User = _user.Text?.Trim() ?? string.Empty;
        connection.Port = int.TryParse(_port.Text?.Trim(), out var port) && port > 0 ? port : 0;
        connection.GitExecutable = _git.Text?.Trim() ?? string.Empty;
        connection.DefaultDirectory = string.IsNullOrWhiteSpace(_defaultDirectory.Text) ? "~" : _defaultDirectory.Text!.Trim();
        connection.AuthMethod = AuthValues[Math.Clamp(_auth.SelectedIndex, 0, AuthValues.Length - 1)];
        connection.UseSshConfig = _useConfig.IsChecked == true;
        connection.PrivateKeyPath = _keyPath.Text?.Trim() ?? string.Empty;
        connection.CertificatePath = _certPath.Text?.Trim() ?? string.Empty;
        return true;
    }

    private void UpdateFieldAvailability()
    {
        var ssh = _kind.SelectedIndex != 1;
        var auth = AuthValues[Math.Clamp(_auth.SelectedIndex, 0, AuthValues.Length - 1)];
        _target.PlaceholderText = ssh ? Strings.Sources_TargetSshPlaceholder : Strings.Sources_TargetWslPlaceholder;
        _user.IsEnabled = ssh;
        _port.IsEnabled = ssh;
        _auth.IsEnabled = ssh;
        _useConfig.IsEnabled = ssh;
        var needsKey = ssh && auth is "key" or "certificate";
        _keyPath.IsEnabled = needsKey;
        _keyBrowse.IsEnabled = needsKey;
        var needsCertificate = ssh && auth == "certificate";
        _certPath.IsEnabled = needsCertificate;
        _certBrowse.IsEnabled = needsCertificate;
        _secretNote.IsVisible = ssh;
        _wslNote.IsVisible = !ssh;
    }

    private void AddConnection(string kind)
    {
        if (_selected is not null)
        {
            ApplyEditorTo(_selected);
        }

        var baseName = kind == "wsl" ? Strings.Sources_NewWsl : Strings.Sources_NewSsh;
        var name = baseName;
        for (var n = 2; _items.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
        {
            name = $"{baseName} {n}";
        }

        var connection = new ConnectionSetting
        {
            Name = name,
            Kind = kind,
            DefaultDirectory = "~",
            AuthMethod = "config",
            UseSshConfig = true,
            Target = kind == "wsl" ? (TryFirstWslDistribution() ?? string.Empty) : string.Empty
        };
        _items.Add(connection);
        _selected = null;
        RefreshList();
        _list.SelectedItem = connection;
        _list.ScrollIntoView(connection);
    }

    private string? TryFirstWslDistribution()
    {
        try
        {
            var task = Avgit.Git.WslGitHost.ListDistributionsAsync();
            if (task.Wait(TimeSpan.FromSeconds(2)))
            {
                return task.Result.FirstOrDefault();
            }
        }
        catch
        {
            // WSL is optional.
        }

        return null;
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItem is not ConnectionSetting selected)
        {
            return;
        }

        _selected = null;
        _items.Remove(selected);
        RefreshList();
        if (_items.Count > 0)
        {
            _list.SelectedIndex = 0;
        }
        else
        {
            _loading = true;
            ClearEditor();
            _loading = false;
            UpdateFieldAvailability();
        }
    }

    private void RefreshList()
    {
        _list.ItemsSource = null;
        _list.ItemsSource = _items;
    }

    private bool Validate(ConnectionSetting connection, out string? error)
    {
        if (string.IsNullOrWhiteSpace(connection.Name))
        {
            error = Strings.Sources_NameRequired;
            return false;
        }

        if (string.Equals(connection.Name, Strings.Main_SourceLocal, StringComparison.OrdinalIgnoreCase))
        {
            error = Strings.Sources_NameReserved;
            return false;
        }

        if (_items.Count(c => !ReferenceEquals(c, connection)
                              && string.Equals(c.Name, connection.Name, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            error = Strings.Sources_NameDuplicate;
            return false;
        }

        if (string.IsNullOrWhiteSpace(connection.Target))
        {
            error = Strings.Sources_TargetRequired;
            return false;
        }

        if (ReferenceEquals(connection, _selected) && _port.IsEnabled)
        {
            var portText = _port.Text?.Trim() ?? string.Empty;
            if (portText.Length > 0 && (!int.TryParse(portText, out var port) || port < 1 || port > 65535))
            {
                error = Strings.Sources_PortInvalid;
                return false;
            }
        }

        if (connection.IsSsh)
        {
            if (connection.AuthMethod is "key" or "certificate" && string.IsNullOrWhiteSpace(connection.PrivateKeyPath))
            {
                error = Strings.Sources_KeyRequired;
                return false;
            }

            if (connection.AuthMethod == "certificate" && string.IsNullOrWhiteSpace(connection.CertificatePath))
            {
                error = Strings.Sources_CertificateRequired;
                return false;
            }
        }

        error = null;
        return true;
    }

    private void Save()
    {
        if (_selected is not null)
        {
            ApplyEditorTo(_selected);
        }

        foreach (ConnectionSetting connection in _items)
        {
            if (!Validate(connection, out var error))
            {
                _list.SelectedItem = connection;
                _status.Text = error;
                return;
            }
        }

        _settings.Settings.Connections = _items.Select(c => c.Clone()).ToList();
        _settings.Save();
        _vm.ReloadSourcesFromSettings();
        _status.Text = Strings.Sources_Saved;
        RefreshList();
    }

    private async Task TestAsync()
    {
        if (_selected is null)
        {
            _status.Text = Strings.Sources_TargetRequired;
            return;
        }

        ApplyEditorTo(_selected);
        if (!Validate(_selected, out var error))
        {
            _status.Text = error;
            return;
        }

        _status.Text = Strings.Sources_Testing;
        (bool success, string message) = await _vm.TestConnectionAsync(_selected.Clone());
        _status.Text = message;
        _ = success;
    }
}
