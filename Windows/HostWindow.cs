using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.Win32;

namespace OpenDesk;

internal sealed class HostWindow : Form
{
    private static readonly Color Ink = Color.FromArgb(241, 241, 249);
    private static readonly Color Muted = Color.FromArgb(170, 173, 191);
    private static readonly Color Surface = Color.FromArgb(42, 45, 60);
    private static readonly Color Mint = Color.FromArgb(186, 174, 255);
    private static readonly Color Card = Color.FromArgb(29, 32, 44);
    private static readonly Color Line = Color.FromArgb(62, 66, 83);
    private const string RepositoryUrl = "https://github.com/Lostepic/OpenDesk";

    private readonly Icon appIcon = new(typeof(HostWindow), "AppIcon.ico");
    private Icon? windowIcon;
    private readonly ComboBox displays = Picker("Display");
    private readonly ComboBox networks = Picker("Network adapter");
    private readonly ComboBox profiles = Picker("Stream quality");
    private readonly ComboBox audioOutputs = Picker("Parent playback device");
    private readonly CheckBox mirrorSound = new()
    {
        Text = "Mirror PC audio on this display", AutoSize = true, Enabled = false,
        ForeColor = Ink, Margin = new Padding(0, 4, 0, 6)
    };
    private readonly Label audioStatus = TextLabel("", Muted);
    private bool updatingAudio;
    private readonly Button share = ActionButton("Start sharing", primary: true);
    private readonly Button detect = ActionButton("Refresh");
    private readonly Button copy = ActionButton("Copy link");
    private readonly Button disconnect = ActionButton("Disconnect");
    private readonly CheckBox touchControl = new()
    {
        Text = "Allow touch control from approved viewers", Checked = true, AutoSize = true,
        ForeColor = Ink, Margin = new Padding(0, 4, 0, 6)
    };
    private readonly DisplayCard[] deviceCards = [new(), new()];
    private readonly Label emptyDevices = TextLabel("Open the Android viewer and select this PC to connect a display.", Muted);
    private readonly Label selectedDetails = TextLabel("", Muted);
    private readonly Label selectedMetrics = TextLabel("", Mint);
    private readonly CheckBox selectedTouch = new()
    {
        Text = "Allow touch on this display", AutoSize = true, ForeColor = Ink, Margin = new Padding(0, 6, 12, 6)
    };
    private Guid? selectedId;
    private bool updatingCards;
    private ConnectedDevice? SelectedDevice => deviceCards.Select(card => card.Device).FirstOrDefault(d => d?.Id == selectedId && d is not null);
    private readonly TextBox invite = new()
    {
        AccessibleName = "Viewer link", Dock = DockStyle.Fill, ReadOnly = true,
        BackColor = Surface, ForeColor = Ink, Margin = new Padding(0, 4, 10, 0)
    };
    private readonly Label status = TextLabel("Ready to share", Mint, bold: true);
    private readonly Label deviceStatus = TextLabel("Starting LAN discovery…", Muted, bottom: 12);
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 400 };
    private ShareSession? session;
    private ViewerPreferences? preferences;
    private DeviceConnections? devices;
    private string? manualDisplayReservation;
    private bool switchingNetwork;
    private bool disconnecting;
    private volatile bool touchAllowed = true;
    private volatile StreamProfile selectedProfile = StreamProfile.All[2];
    private bool refreshing;
    private bool changing;
    private bool closeRequested;
    private bool locked;
    private long copiedAt = -2500;

    internal HostWindow()
    {
        Text = "OpenDesk";
        BackColor = Color.FromArgb(19, 21, 30);
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(812, Math.Min(790, Math.Max(590, Screen.PrimaryScreen!.WorkingArea.Height - 90)));
        MinimumSize = new Size(580, 465);
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        layout.Controls.Add(scroll, 0, 0);
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Padding = new Padding(28, 20, 28, 12)
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.Controls.Add(body);
        layout.Controls.Add(CreateFooter(), 0, 1);
        body.Controls.Add(CreateHeader());
        deviceStatus.Margin = new Padding(2, 1, 0, 12);
        body.Controls.Add(deviceStatus);
        var displaysTab = ActionButton("Displays");
        var connectionTab = ActionButton("Connection");
        var browserTab = ActionButton("Browser sharing");
        body.Controls.Add(ButtonRow(displaysTab, connectionTab, browserTab));
        var displayPage = AddPage(body);
        var connectionPage = AddPage(body);
        var browserPage = AddPage(body);
        var devicesCard = Section(displayPage, "Connected displays", canvas: true);
        var cards = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 210, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 6, 0, 0),
            AccessibleName = "Connected devices"
        };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (int i = 0; i < deviceCards.Length; i++)
        {
            var card = deviceCards[i];
            card.Margin = i == 0 ? new Padding(0, 0, 6, 0) : new Padding(6, 0, 0, 0);
            cards.Controls.Add(card, i, 0);
            card.Visible = false;
            card.CheckedChanged += (_, _) =>
            {
                if (updatingCards || !card.Checked || card.Device is null) return;
                selectedId = card.Device.Id;
                UpdateDisconnectButton();
            };
        }
        emptyDevices.Margin = new Padding(0, 20, 0, 20);
        devicesCard.Controls.Add(cards);
        devicesCard.Controls.Add(emptyDevices);
        cards.Visible = false;
        var controlsCard = Section(displayPage, "Display controls");
        controlsCard.Controls.Add(selectedDetails);
        selectedMetrics.Margin = new Padding(0, 4, 0, 7);
        controlsCard.Controls.Add(selectedMetrics);
        controlsCard.Controls.Add(selectedTouch);
        controlsCard.Controls.Add(mirrorSound);
        controlsCard.Controls.Add(ButtonRow(disconnect));
        selectedTouch.CheckedChanged += (_, _) =>
        {
            if (updatingAudio || SelectedDevice is not { } device) return;
            devices?.SetTouch(device.Id, selectedTouch.Checked);
            UpdateDeviceList();
        };

        var settings = ActionButton("Display settings");
        settings.Click += (_, _) => OpenDisplaySettings();

        var fingerprint = ActionButton("Pair Android viewer");
        fingerprint.Click += (_, _) => MessageBox.Show(this,
            "Compare this pairing code with the Android viewer. Confirm on Android only if both codes match.\n\n" +
            string.Join(" ", Enumerable.Range(0, 4).Select(index => HostCertificate.Fingerprint.Substring(index * 4, 4))) +
            "\n\nFull certificate fingerprint for browser verification:\n" + HostCertificate.Fingerprint,
            "Pair Android viewer");
        devicesCard.Controls.Add(ButtonRow(fingerprint, settings));

        var audioCard = Section(connectionPage, "Audio mirroring");
        var refreshAudio = ActionButton("Refresh outputs");
        audioCard.Controls.Add(WithButton(audioOutputs, refreshAudio, "Parent playback device"));
        audioCard.Controls.Add(audioStatus);
        refreshAudio.Click += (_, _) => RefreshAudioOutputs();
        audioOutputs.SelectedIndexChanged += (_, _) =>
        {
            if (!updatingAudio && audioOutputs.SelectedItem is AudioOutput output)
            {
                devices?.Audio.SetParent(output.Id);
                UpdateDisconnectButton();
            }
        };
        mirrorSound.CheckedChanged += (_, _) =>
        {
            if (!updatingAudio && SelectedDevice is ConnectedDevice device)
            {
                devices?.SetAudio(device.Id, mirrorSound.Checked);
                UpdateDeviceList();
            }
        };

        var networkCard = Section(connectionPage, "Connection settings");
        var connectionFields = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty, ColumnCount = 2
        };
        connectionFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        connectionFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        var adapter = WithButton(networks, null, "Network adapter");
        adapter.Margin = new Padding(0, 5, 14, 7);
        connectionFields.Controls.Add(adapter, 0, 0);
        connectionFields.Controls.Add(WithButton(profiles, null, "Stream quality"), 1, 0);
        networkCard.Controls.Add(connectionFields);
        networkCard.Controls.Add(touchControl);

        var browserCard = Section(browserPage, "Browser sharing");
        browserCard.Controls.Add(WithButton(displays, detect, "Display"));
        browserCard.Controls.Add(ButtonRow(share));
        status.Margin = new Padding(0, 6, 0, 0);
        browserCard.Controls.Add(status);
        browserCard.Controls.Add(WithButton(invite, copy, "Viewer link"));

        var tabs = new[] { displaysTab, connectionTab, browserTab };
        var pages = new[] { displayPage, connectionPage, browserPage };
        void SelectPage(int index)
        {
            body.SuspendLayout();
            for (int i = 0; i < pages.Length; i++)
            {
                bool selected = i == index;
                pages[i].Visible = selected;
                tabs[i].BackColor = selected ? Mint : Surface;
                tabs[i].ForeColor = selected ? BackColor : Ink;
                tabs[i].FlatAppearance.MouseOverBackColor = selected ? Color.FromArgb(207, 198, 255) : Line;
            }
            body.ResumeLayout(true);
            scroll.AutoScrollPosition = Point.Empty;
        }
        for (int i = 0; i < tabs.Length; i++)
        {
            int index = i;
            tabs[i].Click += (_, _) => SelectPage(index);
        }
        SelectPage(0);
        profiles.Items.AddRange(StreamProfile.All);
        profiles.SelectedItem = selectedProfile;
        profiles.SelectedIndexChanged += (_, _) =>
        {
            if (profiles.SelectedItem is StreamProfile profile) selectedProfile = profile;
        };
        detect.Click += (_, _) => RefreshChoices();
        networks.SelectedIndexChanged += async (_, _) =>
        {
            if (!refreshing && IsHandleCreated)
                await StartDeviceDiscoveryAsync();
        };
        Shown += async (_, _) => await StartDeviceDiscoveryAsync();
        share.Click += async (_, _) => await ToggleAsync();
        disconnect.Click += async (_, _) => await DisconnectDeviceAsync();
        touchControl.CheckedChanged += (_, _) =>
        {
            touchAllowed = touchControl.Checked;
            UpdateDisconnectButton();
        };
        copy.Click += (_, _) =>
        {
            if (session is null)
                return;
            try
            {
                Clipboard.SetText(session.Invite);
                status.Text = "Viewer link copied";
                copiedAt = Environment.TickCount64;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                status.Text = "Clipboard busy. Select and copy the viewer link.";
            }
        };

        timer.Tick += async (_, _) =>
        {
            UpdateDeviceList();
            if (session is null || changing)
                return;
            if (session.CaptureError is { } error)
            {
                await StopAsync(error);
                RefreshChoices();
            }
            else if (Environment.TickCount64 - copiedAt > 2500)
            {
                int viewers = session.Viewers;
                status.Text = viewers switch
                {
                    0 => "Sharing · waiting for a viewer",
                    1 => "Sharing · 1 viewer",
                    _ => $"Sharing · {viewers} viewers"
                };
            }
        };
        SystemEvents.SessionSwitch += SessionSwitched;
        timer.Start();
        RefreshChoices();
        UpdateControls();
    }

    private void UpdateDeviceList()
    {
        var connected = switchingNetwork || locked ? [] : devices?.GetDevices() ?? [];
        if (devices is not null && networks.SelectedItem is NetworkChoice network && !locked && !switchingNetwork)
        {
            int live = connected.Count(device => device.Live);
            deviceStatus.Text = live > 0
                ? $"LAN viewers · {live} connected · {network.Address}"
                : devices.TopologyError ?? $"Ready for LAN viewers · {network.Address}";
        }
        if (devices?.Audio.Error is { } audioError)
            audioStatus.Text = audioError;
        else if (audioOutputs.SelectedIndex >= 0)
            audioStatus.Text = "Audio plays on this Windows output and each enabled Show.";
        Array.Sort(connected, (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        if (!connected.Any(d => d.Id == selectedId))
            selectedId = connected.FirstOrDefault()?.Id;
        updatingCards = true;
        try
        {
            deviceCards[0].Parent!.Visible = connected.Length > 0;
            emptyDevices.Visible = connected.Length == 0;
            for (int i = 0; i < deviceCards.Length; i++)
            {
                var card = deviceCards[i];
                var device = i < connected.Length ? connected[i] : null;
                card.SetDevice(device);
                card.Visible = device is not null;
                card.Checked = device is not null && device.Id == selectedId;
                if (Visible && WindowState != FormWindowState.Minimized && card.Visible && devices is not null)
                    card.RefreshPreview(devices);
            }
        }
        finally { updatingCards = false; }
        UpdateDisconnectButton();
    }

    private async Task DisconnectDeviceAsync()
    {
        if (!disconnect.Enabled || devices is not { } current || SelectedDevice is not ConnectedDevice device)
            return;
        disconnecting = true;
        UpdateDisconnectButton();
        try
        {
            await current.DisconnectAsync(device.Id);
        }
        finally
        {
            disconnecting = false;
            UpdateDeviceList();
            UpdateDisconnectButton();
        }
    }

    private void UpdateDisconnectButton()
    {
        var device = SelectedDevice;
        selectedDetails.Text = device is null ? "No display selected" : $"{device.Name}   ·   {device.Address}";
        if (device is not null)
        {
            string fps = device.DisplayedFps < 0 ? "—" : device.DisplayedFps.ToString();
            string delay = device.DrawDelayMs < 0 ? "—" : $"{device.DrawDelayMs} ms";
            string audio = device.AudioStreaming ? "Audio streaming" : device.MirrorAudio ? "Audio waiting" : "Audio off";
            selectedMetrics.Text = $"{fps} FPS    ·    Draw delay {delay}    ·    {audio}";
        }
        selectedMetrics.Visible = device is not null;
        disconnect.Enabled = !switchingNetwork && !disconnecting && !locked && device is not null;
        updatingAudio = true;
        mirrorSound.Enabled = disconnect.Enabled && (device!.MirrorAudio || audioOutputs.SelectedIndex >= 0);
        mirrorSound.Checked = device?.MirrorAudio == true;
        selectedTouch.Enabled = disconnect.Enabled && touchAllowed;
        selectedTouch.Checked = touchAllowed && device?.TouchEnabled == true;
        selectedTouch.Text = touchAllowed ? "Allow touch on this display" : "Touch disabled in Connection";
        updatingAudio = false;
    }

    private void RefreshAudioOutputs()
    {
        updatingAudio = true;
        try
        {
            audioOutputs.Items.Clear();
            var outputs = AudioOutput.List();
            audioOutputs.Items.AddRange(outputs);
            int index = Array.FindIndex(outputs, item => item.Id == preferences?.AudioParent);
            if (index < 0 && preferences?.AudioParent is null && outputs.Length > 0)
            {
                index = 0;
                devices?.Audio.SetParent(outputs[index].Id);
            }
            audioOutputs.SelectedIndex = index;
            audioStatus.Text = index < 0 ? "Choose an available Windows playback device." :
                "Audio plays on this Windows output and each enabled Show.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            audioStatus.Text = "Windows playback devices are unavailable. Refresh to try again.";
        }
        finally { updatingAudio = false; }
        UpdateDisconnectButton();
    }

    private void RefreshChoices()
    {
        refreshing = true;
        string? selectedDisplay = (displays.SelectedItem as DisplayChoice)?.DeviceName;
        var selectedNetwork = (networks.SelectedItem as NetworkChoice)?.Address;
        var availableDisplays = DisplayChoice.GetActive();
        var availableNetworks = NetworkChoice.GetAvailable();
        displays.Items.Clear();
        displays.Items.AddRange(availableDisplays);
        int displayIndex = Array.FindIndex(availableDisplays, item => item.DeviceName == selectedDisplay);
        if (availableDisplays.Length > 0)
            displays.SelectedIndex = Math.Max(0, displayIndex);
        networks.Items.Clear();
        networks.Items.AddRange(availableNetworks);
        networks.SelectedIndex = Math.Max(0, Array.FindIndex(availableNetworks, item =>
            item.Address.Equals(selectedNetwork)));
        refreshing = false;
        UpdateControls();
    }

    private async Task StartDeviceDiscoveryAsync()
    {
        if (switchingNetwork || closeRequested)
            return;
        switchingNetwork = true;
        UpdateControls();
        try
        {
            if (devices is not null)
                await devices.DisposeAsync();
            devices = null;
            if (locked || networks.SelectedItem is not NetworkChoice network || IPAddress.IsLoopback(network.Address))
            {
                deviceStatus.Text = "LAN discovery paused";
                return;
            }

            try
            {
                preferences ??= new ViewerPreferences();
                var next = new DeviceConnections(network, ApproveViewerAsync,
                    () => Volatile.Read(ref manualDisplayReservation), () => touchAllowed, () => selectedProfile, preferences);
                try
                {
                    await next.StartAsync();
                    devices = next;
                    RefreshAudioOutputs();
                }
                catch
                {
                    await next.DisposeAsync();
                    throw;
                }
            }
            catch (Exception error)
            {
                deviceStatus.Text = $"Could not start LAN discovery. {error.Message}";
            }
        }
        finally
        {
            switchingNetwork = false;
            UpdateControls();
            if (closeRequested && !IsDisposed)
                BeginInvoke(Close);
        }
    }

    private Task<bool> ApproveViewerAsync(IPAddress peer)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (IsDisposed || !IsHandleCreated)
            return Task.FromResult(false);
        BeginInvoke(() => result.TrySetResult(!locked && !closeRequested && !switchingNetwork &&
            MessageBox.Show(this, $"Allow the device at {peer} to connect as a virtual display?",
                "OpenDesk connection", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes));
        return result.Task;
    }

    private async Task ToggleAsync()
    {
        if (changing)
            return;
        if (session is not null)
        {
            await StopAsync("Sharing stopped");
            return;
        }

        if (locked || networks.SelectedItem is not NetworkChoice network ||
            displays.SelectedItem is not DisplayChoice display ||
            profiles.SelectedItem is not StreamProfile profile)
            return;
        Volatile.Write(ref manualDisplayReservation, display.DeviceName);
        if (devices?.IsUsing(display.DeviceName) == true)
        {
            Volatile.Write(ref manualDisplayReservation, null);
            status.Text = "That display is connected to a LAN viewer.";
            return;
        }

        changing = true;
        UpdateControls();
        var next = new ShareSession(network, display, profile);
        try
        {
            await next.StartAsync();
            session = next;
            invite.Text = next.Invite;
            status.Text = "Sharing · waiting for a viewer";
        }
        catch (Exception error)
        {
            Volatile.Write(ref manualDisplayReservation, null);
            await next.DisposeAsync();
            status.Text = "Could not start sharing";
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            changing = false;
            UpdateControls();
        }

        if (closeRequested)
        {
            if (session is null)
                BeginInvoke(Close);
            else
                await StopAsync("Sharing stopped");
        }
        else if (locked && session is not null)
            await StopAsync("Sharing stopped when Windows locked");
    }

    private async Task StopAsync(string message)
    {
        if (session is null || changing)
            return;

        changing = true;
        var current = session;
        session = null;
        invite.Clear();
        UpdateControls();
        try
        {
            await current.DisposeAsync();
            status.Text = message;
        }
        finally
        {
            Volatile.Write(ref manualDisplayReservation, null);
            changing = false;
            UpdateControls();
            if (closeRequested && !IsDisposed)
                BeginInvoke(Close);
        }
    }

    private void SessionSwitched(object sender, SessionSwitchEventArgs args)
    {
        if (IsHandleCreated && !IsDisposed)
            BeginInvoke(async () =>
            {
                if (args.Reason == SessionSwitchReason.SessionLock)
                {
                    locked = true;
                    await StopAsync("Sharing stopped when Windows locked");
                    await StartDeviceDiscoveryAsync();
                }
                else if (args.Reason == SessionSwitchReason.SessionUnlock)
                {
                    locked = false;
                    await StartDeviceDiscoveryAsync();
                }
                UpdateControls();
            });
    }

    private void UpdateControls()
    {
        bool sharing = session is not null;
        share.Text = sharing ? "Stop sharing" : "Start sharing";
        share.Enabled = !changing && !locked && displays.Items.Count > 0;
        copy.Enabled = sharing && !changing;
        displays.Enabled = profiles.Enabled = detect.Enabled = !sharing && !changing;
        networks.Enabled = !sharing && !changing && !switchingNetwork;
        UpdateDisconnectButton();
    }

    private void OpenDisplaySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (changing || switchingNetwork || session is not null || devices is not null)
        {
            e.Cancel = true;
            closeRequested = true;
            if (!changing && !switchingNetwork)
                BeginInvoke(async () =>
                {
                    switchingNetwork = true;
                    if (devices is not null)
                        await devices.DisposeAsync();
                    devices = null;
                    switchingNetwork = false;
                    await StopAsync("Sharing stopped");
                    if (!IsDisposed)
                        BeginInvoke(Close);
                });
        }
        base.OnFormClosing(e);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowIcon();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        SetWindowIcon();
    }

    private void SetWindowIcon()
    {
        int edge = LogicalToDeviceUnits(32);
        var previous = windowIcon;
        windowIcon = new Icon(appIcon, edge, edge);
        Icon = windowIcon;
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.SessionSwitch -= SessionSwitched;
            timer.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            windowIcon?.Dispose();
            appIcon.Dispose();
        }
    }

    private static ComboBox Picker(string name) => new()
    {
        AccessibleName = name, Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList,
        BackColor = Surface, ForeColor = Ink, FlatStyle = FlatStyle.Flat,
        Margin = new Padding(0, 4, 10, 0)
    };

    private Control CreateHeader()
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty
        };
        var mark = new PictureBox
        {
            Size = new Size(48, 48), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 10, 0),
            SizeMode = PictureBoxSizeMode.Zoom, TabStop = false
        };
        void SetHeaderImage()
        {
            using var frame = new Icon(appIcon, mark.ClientSize);
            var previous = mark.Image;
            mark.Image = frame.ToBitmap();
            previous?.Dispose();
        }
        SetHeaderImage();
        mark.SizeChanged += (_, _) => SetHeaderImage();
        mark.Disposed += (_, _) => mark.Image?.Dispose();
        var title = TextLabel("OpenDesk", Ink);
        title.Font = new Font("Segoe UI", 27F, FontStyle.Bold);
        title.Anchor = AnchorStyles.Left;
        row.Controls.Add(mark);
        row.Controls.Add(title);
        return row;
    }

    private Control CreateFooter()
    {
        string version = typeof(HostWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? Application.ProductVersion;
        var footer = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty,
            Padding = new Padding(28, 0, 28, 10), BackColor = Card
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var divider = new Panel { Height = 1, Dock = DockStyle.Top, BackColor = Line, Margin = new Padding(0, 0, 0, 10) };
        footer.Controls.Add(divider, 0, 0);
        footer.SetColumnSpan(divider, 2);
        footer.Controls.Add(TextLabel($"Version {version}", Muted), 0, 1);
        var github = new LinkLabel
        {
            Text = "GitHub repository", AccessibleName = "OpenDesk GitHub repository",
            AutoSize = true, Margin = Padding.Empty, LinkColor = Mint, ActiveLinkColor = Ink,
            VisitedLinkColor = Mint
        };
        github.LinkClicked += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(RepositoryUrl) { UseShellExecute = true })?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        footer.Controls.Add(github, 1, 1);
        return footer;
    }

    private static TableLayoutPanel AddPage(TableLayoutPanel parent)
    {
        var page = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 1, Margin = Padding.Empty };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        parent.Controls.Add(page);
        return page;
    }

    private static TableLayoutPanel Section(TableLayoutPanel parent, string title, bool canvas = false)
    {
        var card = new TableLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, ColumnCount = 1, BackColor = canvas ? Color.Transparent : Card,
            Padding = canvas ? new Padding(0, 6, 0, 0) : new Padding(18, 14, 18, 14), Margin = new Padding(0, 12, 0, 0)
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var heading = TextLabel(title, Ink, bottom: 4, bold: true);
        heading.Font = new Font("Segoe UI", 13F, FontStyle.Bold);
        card.Controls.Add(heading);
        parent.Controls.Add(card);
        return card;
    }

    private static Control ButtonRow(params Button[] buttons)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, WrapContents = false, Margin = new Padding(0, 3, 0, 0)
        };
        row.Controls.AddRange(buttons);
        return row;
    }

    private static Label TextLabel(string text, Color color, int bottom = 0, bool bold = false) => new()
    {
        AutoSize = true, MaximumSize = new Size(530, 0), Text = text, ForeColor = color,
        Margin = new Padding(0, 0, 0, bottom),
        Font = bold ? new Font("Segoe UI", 10F, FontStyle.Bold) : null
    };

    private static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, Anchor = AnchorStyles.Left, AutoSize = true, Height = 34,
            MinimumSize = new Size(96, 34), FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Mint : Surface, ForeColor = primary ? Color.FromArgb(30, 24, 50) : Ink,
            Margin = new Padding(0, 0, 10, 0), Padding = new Padding(8, 0, 8, 0)
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(207, 198, 255) : Line;
        return button;
    }

    private static Control WithButton(Control field, Button? button, string label, int fieldHeight = 35)
    {
        var row = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2,
            Margin = new Padding(0, 5, 0, 7)
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, fieldHeight));
        var heading = TextLabel(label, Ink);
        row.Controls.Add(heading, 0, 0);
        row.SetColumnSpan(heading, 2);
        row.Controls.Add(field, 0, 1);
        if (button is not null)
        {
            button.Margin = Padding.Empty;
            row.Controls.Add(button, 1, 1);
        }
        else
        {
            row.SetColumnSpan(field, 2);
            field.Margin = new Padding(0, 4, 0, 0);
        }
        return row;
    }
}
