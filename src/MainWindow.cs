using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Automation;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using WorkBitmap = System.Drawing.Bitmap;

namespace FarmDesk
{
    internal sealed class MainWindow : Window
    {
        private const int StopKey = 0x78, StopHotkeyId = 0x6a34, WmHotkey = 0x0312;
        private const string BlueStacksDownload = "https://support.bluestacks.com/hc/en-us/articles/360061525271-How-to-download-and-install-BlueStacks-5";
        private readonly BlueStacksService blue;
        private readonly DataStore store;
        private readonly ManagerSettings state;
        private readonly StackPanel cardList;
        private readonly ColumnDefinition sidebarColumn;
        private readonly DockPanel sidebar;
        private readonly Button expandSidebar;
        private readonly TextBlock operation, detail, gameHint, runTime;
        private readonly Ellipse statusDot;
        private readonly TextBox batch, price, reserve;
        private readonly Button create, attach, start, stopButton, openGame, close;
        private readonly GameWindowHost gameHost;
        private readonly DispatcherTimer poll, runTimeRefresh;
        private readonly Stopwatch runClock = new Stopwatch();
        private List<DeviceInfo> known = new List<DeviceInfo>();
        private List<PlayerInstance> players = new List<PlayerInstance>();
        private FarmCard selection;
        private FarmCard timedCard;
        private string failureStage, failureScreenshot, screenshotError;
        private readonly HashSet<FarmCard> currentOperations = new HashSet<FarmCard>();
        private readonly Dictionary<string, DateTime> advertisementCooldowns = new Dictionary<string, DateTime>();
        private CancellationTokenSource running;
        private HwndSource source;
        private string cardListKey;
        private bool refreshing, loadingEditor, hotkey, closeAfterStop, closing, switching, pulsing;

        public MainWindow(BlueStacksService blue, DataStore store, ManagerSettings state)
        {
            this.blue = blue;
            this.store = store;
            this.state = state;
            Title = "Hay Day Менеджер";
            MinWidth = 600;
            MinHeight = 400;
            Rect work = SystemParameters.WorkArea;
            Width = Math.Max(MinWidth, work.Width * 0.88);
            Height = Math.Max(MinHeight, work.Height * 0.88);
            Left = work.Left + (work.Width - Width) / 2;
            Top = work.Top + (work.Height - Height) / 2;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Theme.Canvas;
            FontFamily = new FontFamily("Segoe UI");
            UseLayoutRounding = true;

            var root = new Grid();
            sidebarColumn = new ColumnDefinition { Width = new GridLength(204) };
            root.ColumnDefinitions.Add(sidebarColumn);
            root.ColumnDefinitions.Add(new ColumnDefinition());
            Content = root;

            var rail = new Border { Background = Theme.Paper, BorderBrush = Theme.Line, BorderThickness = new Thickness(0, 0, 1, 0) };
            var railContent = new Grid();
            rail.Child = railContent;
            root.Children.Add(rail);

            sidebar = new DockPanel { Margin = new Thickness(10, 4, 10, 10) };
            railContent.Children.Add(sidebar);
            var accountHeader = new DockPanel { Margin = new Thickness(3, 0, 0, 8) };
            var collapse = Theme.IconButton("M 10,3.5 L 5.5,8 10,12.5", "Свернуть список ферм", delegate { SetSidebar(false); });
            DockPanel.SetDock(collapse, Dock.Right);
            accountHeader.Children.Add(collapse);
            accountHeader.Children.Add(Theme.Text("Фермы", 15, Theme.Ink, true));
            DockPanel.SetDock(accountHeader, Dock.Top);
            sidebar.Children.Add(accountHeader);

            var manage = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            create = Theme.Button("Создать", Theme.Shade, Theme.Ink, delegate { Do(blue.OpenManager); });
            create.ToolTip = "Открыть менеджер экземпляров BlueStacks";
            attach = Theme.Button("Подключить", Theme.Shade, Theme.Ink, delegate { ShowAttachMenu(); });
            attach.ToolTip = "Добавить карточку для существующего экземпляра";
            manage.Children.Add(create);
            manage.Children.Add(attach);
            DockPanel.SetDock(manage, Dock.Top);
            sidebar.Children.Add(manage);
            cardList = new StackPanel();
            sidebar.Children.Add(new ScrollViewer { Content = cardList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            expandSidebar = Theme.IconButton("M 6,3.5 L 10.5,8 6,12.5", "Развернуть список ферм", delegate { SetSidebar(true); });
            expandSidebar.HorizontalAlignment = HorizontalAlignment.Center;
            expandSidebar.VerticalAlignment = VerticalAlignment.Top;
            expandSidebar.Margin = new Thickness(0, 4, 0, 0);
            expandSidebar.Visibility = Visibility.Collapsed;
            railContent.Children.Add(expandSidebar);

            var main = new Grid { Margin = new Thickness(10, 4, 10, 6) };
            main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            main.RowDefinitions.Add(new RowDefinition());
            main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(main, 1);
            root.Children.Add(main);

            var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            close = Theme.IconButton("M 4,4 L 12,12 M 12,4 L 4,12", "Закрыть экземпляр BlueStacks", delegate { Do(CloseSelected); });
            close.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(close, Dock.Right);
            toolbar.Children.Add(close);
            var controls = new StackPanel { Orientation = Orientation.Horizontal };
            start = Theme.Button("Старт", Theme.Green, Theme.Dark, async delegate { await RunSelected(); });
            stopButton = Theme.Button("Стоп", Theme.Red, Theme.Dark, delegate { Halt(); });
            controls.Children.Add(start);
            controls.Children.Add(stopButton);
            runTime = Theme.Text("", 12, Theme.Soft);
            runTime.FontFamily = new FontFamily("Consolas");
            runTime.Margin = new Thickness(2, 0, 8, 0);
            runTime.ToolTip = "Время работы фарма";
            runTime.Visibility = Visibility.Collapsed;
            AutomationProperties.SetHelpText(runTime, "Время работы фарма");
            controls.Children.Add(runTime);
            DockPanel.SetDock(controls, Dock.Left);
            toolbar.Children.Add(controls);

            var status = new Grid { Margin = new Thickness(5, 0, 0, 0) };
            status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            status.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            status.ColumnDefinitions.Add(new ColumnDefinition());
            statusDot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
            status.Children.Add(statusDot);
            operation = Theme.Text("", 12, Theme.Soft, true);
            operation.TextWrapping = TextWrapping.NoWrap;
            operation.TextTrimming = TextTrimming.CharacterEllipsis;
            operation.MaxWidth = 225;
            Grid.SetColumn(operation, 1);
            status.Children.Add(operation);
            detail = Theme.Text("", 12, Theme.Soft);
            detail.TextWrapping = TextWrapping.NoWrap;
            detail.TextTrimming = TextTrimming.CharacterEllipsis;
            detail.Margin = new Thickness(9, 0, 0, 0);
            Grid.SetColumn(detail, 2);
            status.Children.Add(detail);
            toolbar.Children.Add(status);
            main.Children.Add(toolbar);

            var screen = new Grid { Background = Theme.Dark, ClipToBounds = true };
            Grid.SetRow(screen, 1);
            main.Children.Add(screen);
            gameHost = new GameWindowHost
            {
                Visibility = Visibility.Hidden,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            screen.Children.Add(gameHost);
            LocationChanged += delegate { gameHost.Fit(); };
            StateChanged += delegate { Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)gameHost.Fit); };
            var placeholder = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            gameHint = Theme.Text("", 14, Theme.Soft);
            gameHint.TextAlignment = TextAlignment.Center;
            placeholder.Children.Add(gameHint);
            openGame = Theme.Button(blue.PlayerPath == null ? "Скачать BlueStacks 5" : "Открыть Hay Day",
                Theme.Shade, Theme.Ink, async delegate
                {
                    if (blue.PlayerPath == null)
                        Do(() => { using (Process.Start(new ProcessStartInfo(BlueStacksDownload) { UseShellExecute = true })) { } });
                    else await OpenFarm(selection);
                });
            openGame.HorizontalAlignment = HorizontalAlignment.Center;
            openGame.Margin = new Thickness(0, 8, 0, 0);
            placeholder.Children.Add(openGame);
            screen.Children.Add(placeholder);
            screen.SizeChanged += delegate
            {
                double height = Math.Min(screen.ActualHeight, screen.ActualWidth * 9 / 16);
                gameHost.Width = height * 16 / 9;
                gameHost.Height = height;
            };

            var fields = new WrapPanel { Margin = new Thickness(1, 7, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            reserve = Numeric(fields, "Запас пшеницы");
            price = Numeric(fields, "Цена партии, мон.");
            batch = Numeric(fields, "Размер партии");
            foreach (TextBox field in new[] { reserve, price, batch })
                field.LostKeyboardFocus += delegate { SaveEditorQuietly(); };
            Grid.SetRow(fields, 2);
            main.Children.Add(fields);

            SourceInitialized += delegate
            {
                source = (HwndSource)PresentationSource.FromVisual(this);
                source.AddHook(HotkeyHook);
                int dark = 1;
                DwmSetWindowAttribute(source.Handle, 20, ref dark, sizeof(int));
                int caption = 0x001A1613;
                DwmSetWindowAttribute(source.Handle, 35, ref caption, sizeof(int));
                hotkey = RegisterHotKey(source.Handle, StopHotkeyId, 0x4000, StopKey);
                if (hotkey) stopButton.ToolTip = "Остановить фарм · F9";
            };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs args)
            {
                if (running != null) { args.Cancel = true; closeAfterStop = true; Halt(); return; }
                if (switching) { args.Cancel = true; closeAfterStop = true; return; }
                try { DetachGameWindow(); }
                catch (Exception error) { args.Cancel = true; SetDetail(error.Message); return; }
                closing = true;
                SaveEditorQuietly();
                if (source != null && hotkey) UnregisterHotKey(source.Handle, StopHotkeyId);
                poll.Stop();
            };
            poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            poll.Tick += async delegate { await RefreshEnvironment(); };
            runTimeRefresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            runTimeRefresh.Tick += delegate { UpdateRunTime(); };
            Loaded += async delegate
            {
                WindowState = WindowState.Maximized;
                await RefreshEnvironment();
                if (!closing) poll.Start();
            };
            Select(state.Cards.FirstOrDefault());
        }

        private void SetSidebar(bool expanded)
        {
            sidebar.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            expandSidebar.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
            sidebarColumn.Width = new GridLength(expanded ? 204 : 40);
        }

        private static TextBox Numeric(Panel target, string label)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 15, 0) };
            group.Children.Add(Theme.Text(label, 12, Theme.Soft));
            var box = new TextBox
            {
                Width = 54, MinHeight = 27, Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(7, 3, 7, 3), VerticalContentAlignment = VerticalAlignment.Center,
                BorderBrush = Theme.Line, Background = Theme.Paper,
                Foreground = Theme.Ink, CaretBrush = Theme.Ink, SelectionBrush = Theme.Green, FontSize = 12
            };
            AutomationProperties.SetName(box, label);
            group.Children.Add(box);
            target.Children.Add(group);
            return box;
        }

        private async Task RefreshEnvironment()
        {
            if (refreshing || switching) return;
            refreshing = true;
            try
            {
                var probe = await Task.Run(() => Tuple.Create(blue.ReadDevices(), blue.ReadPlayers()));
                if (closing || switching) return;
                known = probe.Item1;
                players = probe.Item2;
                PlayerInstance open = players.Count == 1 ? players[0] : null;
                if (state.Cards.Count == 0)
                {
                    DeviceInfo initial = known.FirstOrDefault(device => open != null && device.Id == open.InstanceId)
                        ?? known.FirstOrDefault(device => device.Id == "Pie64")
                        ?? (known.Count == 1 ? known[0] : null);
                    if (initial != null)
                    {
                        FarmCard card = state.Attach(initial.Id);
                        Save();
                        Select(card);
                    }
                }
                if (!poll.IsEnabled && open != null)
                {
                    FarmCard card = state.Cards.FirstOrDefault(item => item.InstanceId == open.InstanceId);
                    if (card != null && !ReferenceEquals(card, selection)) Select(card);
                }
                if (selection != null && selection.LastOperation == "Закрываю Android" && Player(selection.InstanceId) == null)
                    SetStage(selection, "Ферма закрыта", "");
                DrawCards();
                ShowSelectedGame();
                if (selection == null || !currentOperations.Contains(selection)) ShowOperation();
                UpdateButtons();
            }
            catch (Exception error) { SetDetail(error.Message); }
            finally { refreshing = false; }
        }

        private void DrawCards()
        {
            string key = (running != null || switching ? "busy|" : "idle|") + String.Join("|", state.Cards.Select(card =>
                card.InstanceId + ":" + ReferenceEquals(card, selection) + ":" + (Player(card.InstanceId) != null)));
            if (key == cardListKey) return;
            cardListKey = key;
            cardList.Children.Clear();
            foreach (FarmCard card in state.Cards)
            {
                bool selected = ReferenceEquals(card, selection);
                string label = String.Format("#{0:00}  {1}", card.Number, card.InstanceId);
                var button = Theme.Button(label, selected ? Theme.GreenLight : Theme.Shade, Theme.Ink,
                    async delegate { await OpenFarm(card); });
                button.Margin = new Thickness(0, 0, 0, 6);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.IsEnabled = running == null && !switching;
                button.ToolTip = card.Comment;
                cardList.Children.Add(button);
            }
        }

        private void Select(FarmCard card)
        {
            selection = card;
            loadingEditor = true;
            try
            {
                FarmOptions opts = card == null ? new FarmOptions() : card.Options;
                batch.Text = opts.Batch.ToString(CultureInfo.InvariantCulture);
                price.Text = opts.Price.ToString(CultureInfo.InvariantCulture);
                reserve.Text = opts.Reserve.ToString(CultureInfo.InvariantCulture);
            }
            finally { loadingEditor = false; }
            ShowOperation();
            ShowSelectedGame();
            DrawCards();
            UpdateButtons();
        }

        private void ShowOperation()
        {
            string label = selection == null ? "Выбери ферму" : Player(selection.InstanceId) != null ? "Ферма открыта" : "Ферма закрыта";
            bool current = selection != null && currentOperations.Contains(selection);
            if (current && !String.IsNullOrEmpty(selection.LastOperation)) label = selection.LastOperation;
            bool failed = label.StartsWith("Ошибка", StringComparison.Ordinal);
            bool active = (running != null || switching || label == "Закрываю Android") && !failed;
            operation.Text = label;
            operation.ToolTip = label;
            statusDot.Fill = failed || label == "Остановлено" ? Theme.Red : active ? Theme.Green : Theme.Soft;
            if (pulsing != active)
            {
                pulsing = active;
                statusDot.BeginAnimation(OpacityProperty, active
                    ? new DoubleAnimation(0.32, 1, TimeSpan.FromMilliseconds(620))
                        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
                    : null);
            }
            SetDetail(current && !label.StartsWith("Цикл завершён", StringComparison.Ordinal) ? selection.LastDetail : "");
            UpdateRunTime();
        }

        private void UpdateRunTime()
        {
            bool visible = timedCard != null && ReferenceEquals(timedCard, selection);
            runTime.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;
            TimeSpan elapsed = runClock.Elapsed;
            runTime.Text = String.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}",
                (long)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);
        }

        private void SetDetail(string text)
        {
            detail.Text = text ?? "";
            detail.ToolTip = detail.Text.Length == 0 ? null : detail.Text;
        }

        private void UpdateButtons()
        {
            bool idle = running == null && !switching;
            bool exists = selection != null;
            PlayerInstance selectedPlayer = exists ? Player(selection.InstanceId) : null;
            bool player = selectedPlayer != null && selectedPlayer.Handle != IntPtr.Zero;
            bool blueStacksInstalled = blue.PlayerPath != null;
            create.IsEnabled = attach.IsEnabled = idle && blueStacksInstalled;
            start.IsEnabled = idle && exists && blueStacksInstalled;
            stopButton.IsEnabled = running != null;
            batch.IsEnabled = price.IsEnabled = reserve.IsEnabled = idle && exists;
            openGame.IsEnabled = idle && (exists || !blueStacksInstalled);
            close.IsEnabled = idle && player;
            close.Visibility = player ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowAttachMenu()
        {
            var menu = new ContextMenu { PlacementTarget = attach, Background = Theme.Paper, Foreground = Theme.Ink, BorderBrush = Theme.Line };
            foreach (DeviceInfo device in known.Where(item => state.Cards.All(card => card.InstanceId != item.Id)))
            {
                DeviceInfo target = device;
                var item = new MenuItem { Header = String.Format("{0} · {1}", device.Id, device.Name), Foreground = Theme.Ink };
                item.Click += delegate { Do(delegate
                {
                    if (running != null || switching) return;
                    SaveEditor();
                    FarmCard card = state.Attach(target.Id);
                    Save();
                    if (selection == null) Select(card);
                    else DrawCards();
                }); };
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = "Нет новых экземпляров", IsEnabled = false });
            menu.IsOpen = true;
        }

        private void ShowSelectedGame()
        {
            if (!IsLoaded || closing) return;
            PlayerInstance player = selection == null ? null : Player(selection.InstanceId);
            if (!switching) ShowGameWindow(player);
        }

        private void ShowGameWindow(PlayerInstance player)
        {
            if (!IsLoaded || closing) return;
            try
            {
                PlayerInstance docked = gameHost.Player;
                if (docked != null && (player == null || docked.Handle != player.Handle)) DetachGameWindow();
                if (player != null && player.Handle != IntPtr.Zero)
                {
                    gameHost.Visibility = Visibility.Visible;
                    if (gameHost.Attach(player))
                    {
                        if (gameHost.Player != docked) blue.SetEmbeddedPlayer(gameHost.Player);
                        gameHint.Visibility = openGame.Visibility = Visibility.Collapsed;
                        return;
                    }
                }
                gameHint.Text = blue.PlayerPath == null ? "BlueStacks 5 не найден. Установи его и перезапусти менеджер."
                    : switching ? "Переключаю ферму…" : selection == null ? "Выбери карточку фермы"
                    : player == null ? "" : "Подключаю экран Android…";
            }
            catch (Exception error) { gameHint.Text = "Экран Android недоступен · " + error.Message; }
            gameHint.Visibility = gameHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            openGame.Visibility = (blue.PlayerPath == null || selection != null && player == null) && !switching
                ? Visibility.Visible : Visibility.Collapsed;
            gameHost.Visibility = Visibility.Hidden;
        }

        private void DetachGameWindow()
        {
            gameHost.Detach();
            blue.SetEmbeddedPlayer(null);
        }

        private async Task OpenFarm(FarmCard card)
        {
            if (card == null || running != null || switching) return;
            try { SaveEditor(); }
            catch (Exception error) { SetDetail(error.Message); return; }
            switching = true;
            Select(card);
            try
            {
                PlayerInstance player = await EnsureGame(card, CancellationToken.None);
                ShowGameWindow(player);
                SetStage(card, "Ферма открыта", "");
            }
            catch (Exception error) { SetStage(card, "Ошибка открытия", error.Message); }
            finally
            {
                switching = false;
                DrawCards();
                UpdateButtons();
                ShowOperation();
            }
            if (closeAfterStop) Close();
            else await RefreshEnvironment();
        }

        private async Task<PlayerInstance> EnsureGame(FarmCard card, CancellationToken token)
        {
            List<PlayerInstance> open = await Task.Run(() => blue.ReadPlayers(), token);
            if (open.Count > 1) throw new CycleStop("Закрой лишние окна BlueStacks. Менеджер работает с одним экземпляром.");
            PlayerInstance previous = open.SingleOrDefault();
            if (previous != null && previous.InstanceId != card.InstanceId)
            {
                if (previous.InstanceId == null || !state.Cards.Any(item => item.InstanceId == previous.InstanceId))
                    throw new CycleStop("Закрой открытый экземпляр BlueStacks перед переключением.");
                SetStage(card, "Закрываю предыдущую ферму", "");
                ShowGameWindow(null);
                if (!blue.RequestClose(previous.InstanceId))
                    throw new CycleStop("Не удалось закрыть предыдущий экземпляр. Попробуй закрыть его в BlueStacks.");
                for (int attempt = 0; attempt < 120; attempt++)
                {
                    await Task.Delay(500, token);
                    if (!await Task.Run(() => blue.ReadPlayers().Any(player => player.ProcessId == previous.ProcessId), token))
                    {
                        previous = null;
                        break;
                    }
                    if (attempt == 9)
                        SetStage(card, "Ожидаю закрытия", "Если BlueStacks показал диалог, подтверди закрытие.");
                }
                if (previous != null) throw new CycleStop("BlueStacks не подтвердил закрытие предыдущего экземпляра.");
            }
            open = await Task.Run(() => blue.ReadPlayers(), token);
            if (open.Count > 1 || open.Any(player => player.InstanceId != card.InstanceId))
                throw new CycleStop("Обнаружено другое окно BlueStacks. Закрой его перед открытием фермы.");
            PlayerInstance existing = open.SingleOrDefault();
            if (existing != null && existing.Handle != IntPtr.Zero)
                return existing;
            SetStage(card, "Открываю ферму", "");
            if (existing == null) blue.OpenGame(card.InstanceId);
            return await WaitForPlayer(card.InstanceId, token);
        }

        private void CloseSelected()
        {
            FarmCard card = selection;
            if (card == null || running != null || switching) return;
            if (!blue.RequestClose(card.InstanceId)) throw new CycleStop("Окно экземпляра закрыто или ещё загружается.");
            SetStage(card, "Закрываю Android", "");
            UpdateButtons();
        }

        private async Task RunSelected()
        {
            if (running != null || switching || selection == null) return;
            FarmCard card = selection;
            try { SaveEditor(); }
            catch (Exception error) { SetDetail(error.Message); return; }
            running = new CancellationTokenSource();
            CancellationToken token = running.Token;
            timedCard = card;
            failureStage = failureScreenshot = screenshotError = null;
            runClock.Restart();
            runTimeRefresh.Start();
            try
            {
                DrawCards();
                UpdateButtons();
                SetStage(card, "Запускаю фарм", "");
                var detectedProfiles = new Dictionary<string, FarmCalibration>(StringComparer.Ordinal);
                using (var vision = new ObjectVision())
                {
                    bool first = true;
                    int? siloCapacity = null;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        siloCapacity = await RunLive(card, token, first, detectedProfiles, vision, siloCapacity);
                        first = false;
                    }
                }
            }
            catch (OperationCanceledException) { SetStage(card, "Остановлено", ""); }
            catch (Exception error)
            {
                runClock.Stop();
                string message = error.Message;
                try
                {
                    store.AppendCycleError(card.InstanceId, failureStage ?? card.LastOperation, runClock.Elapsed,
                        error, failureScreenshot, screenshotError);
                }
                catch (Exception logError) { message += " Журнал не записан. " + logError.Message; }
                SetStage(card, "Ошибка цикла", message);
            }
            finally
            {
                runClock.Stop();
                runTimeRefresh.Stop();
                running.Dispose();
                running = null;
                DrawCards();
                UpdateButtons();
                ShowOperation();
                if (closeAfterStop) Close();
            }
        }

        private async Task<int?> RunLive(FarmCard card, CancellationToken token, bool first,
            Dictionary<string, FarmCalibration> detectedProfiles, ObjectVision vision, int? siloCapacity)
        {
            FarmCalibration profile;
            if (!detectedProfiles.TryGetValue(card.InstanceId, out profile)) profile = DataStore.ReadDefaultCalibration();
            bool detectField = profile.Plots.Count == 0;
            string[] missing = profile.MissingForRun(repeat: true, requireField: !detectField);
            if (missing.Length != 0) throw new CycleStop("Не хватает образцов распознавания. " + String.Join(", ", missing.Take(6)) + ".");
            FarmOptions options = card.Options.Copy();
            int plotCount = profile.PlotPoints().Length;
            options.Reserve = Math.Max(options.Reserve, plotCount);
            options.Validate(plotCount);
            bool started = Player(card.InstanceId) == null;
            PlayerInstance player = await EnsureGame(card, token);
            ShowGameWindow(player);
            var surface = new DesktopSurface(player, this.source == null ? IntPtr.Zero : this.source.Handle);
            await surface.ActivateAsync(token);
            VisualRegion viewport = await Task.Run(() => surface.DetectGameViewport(profile), token);
            if (viewport == null && first)
            {
                if (!started) blue.OpenGame(card.InstanceId);
                for (int attempt = 0; viewport == null && attempt < 50; attempt++)
                {
                    await Task.Delay(800, token);
                    viewport = await Task.Run(() => surface.DetectGameViewport(profile), token);
                }
            }
            if (viewport == null) throw new CycleStop("Не найдена игровая область BlueStacks. Покажи экран фермы целиком.");
            profile.Viewport = viewport;
            var ocr = new NumberReader();
            DateTime nextAdvertisement;
            advertisementCooldowns.TryGetValue(card.InstanceId, out nextAdvertisement);
            using (var cycle = new LiveCycle(surface, profile, options, ocr, vision, token, (operation, snapshot) =>
                PostStage(card, operation, snapshot, token), nextAdvertisement))
            {
                cycle.SiloCapacity = siloCapacity;
                try
                {
                    bool empty = false;
                    if (first)
                    {
                        empty = await InspectInitialField(cycle, surface, profile.Viewport, card.InstanceId, false, detectField, token);
                        if (detectField) detectedProfiles[card.InstanceId] = profile;
                    }
                    CycleResult result = await Task.Run(() => cycle.RunAsync(first && !empty), token);
                    string summary = String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                            "Посев {0} · сбор {1} · пересев {2} · выставлено {3} шт. · партий {4} по {5} мон. · остаток {6} · {7:0.0} с",
                            result.Sown, result.Harvested, result.Replanted, result.Listed, result.Listings, options.Price,
                            result.RemainingStock >= 0 ? result.RemainingStock.ToString(CultureInfo.InvariantCulture) : "—",
                            result.Duration.TotalSeconds)
                            + (result.CollectedSales == 0 ? "" : " · получены монеты из ячеек " + result.CollectedSales)
                            + (result.Advertised ? " · бесплатное объявление" : "");
                    card.LastCycleSummary = summary;
                    SetStage(card, result.FinalStatus, summary);
                    return cycle.SiloCapacity;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    runClock.Stop();
                    failureStage = cycle.CurrentStage;
                    try
                    {
                        using (WorkBitmap last = cycle.LastScreen())
                            if (last != null) card.LastScreenshot = failureScreenshot = store.SaveScreenshot(card.InstanceId, last);
                    }
                    catch (Exception captureError) { screenshotError = captureError.Message; }
                    throw;
                }
                finally { advertisementCooldowns[card.InstanceId] = cycle.NextAdvertisementUtc; }
            }
        }

        private async Task<bool> InspectInitialField(LiveCycle cycle, DesktopSurface surface, VisualRegion viewport,
            string instance, bool shared, bool automatic, CancellationToken token)
        {
            ZoomControl control = shared || automatic ? blue.ReadZoomControl() : ZoomControl.None;
            bool restoreControls = false;
            Func<System.Drawing.Point, Task> zoomOut = null;
            if (control != ZoomControl.None)
                zoomOut = async delegate(System.Drawing.Point ground)
                {
                    if (blue.ReadGameControlsEnabled(instance) == false)
                    {
                        if (!blue.HasGameControlsShortcut())
                            throw new CycleStop("Управление BlueStacks выключено. Включи его или верни сочетание Ctrl + Shift + F10.");
                        restoreControls = true;
                        await SetGameControls(surface, instance, true, token).ConfigureAwait(false);
                    }
                    await surface.ZoomOutAsync(viewport, ground, control, automatic ? 2 : 1, token).ConfigureAwait(false);
                };

            bool empty = false;
            ExceptionDispatchInfo failure = null;
            try { empty = await Task.Run(() => cycle.InspectInitialFieldAsync(shared, zoomOut, automatic), token); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }

            if (restoreControls && blue.ReadGameControlsEnabled(instance) == true)
                await SetGameControls(surface, instance, false, CancellationToken.None);
            if (failure != null) failure.Throw();
            return empty;
        }

        private async Task SetGameControls(DesktopSurface surface, string instance, bool enabled, CancellationToken token)
        {
            await surface.ToggleGameControlsAsync(token).ConfigureAwait(false);
            for (int check = 0; check < 12; check++)
            {
                if (blue.ReadGameControlsEnabled(instance) == enabled) return;
                await Task.Delay(125, token).ConfigureAwait(false);
            }
            throw new CycleStop(enabled ? "BlueStacks не подтвердил включение управления для отдаления камеры." :
                "BlueStacks не подтвердил возврат исходного состояния управления.");
        }

        private async Task<PlayerInstance> WaitForPlayer(string instance, CancellationToken token)
        {
            for (int attempt = 0; attempt < 70; attempt++)
            {
                token.ThrowIfCancellationRequested();
                PlayerInstance player = await Task.Run(() => blue.ReadPlayers()
                    .FirstOrDefault(item => item.InstanceId == instance && item.Handle != IntPtr.Zero));
                if (player != null) return player;
                await Task.Delay(550, token);
            }
            throw new CycleStop("BlueStacks не открыл окно выбранного экземпляра.");
        }

        private void PostStage(FarmCard card, string stateText, WorkBitmap frame, CancellationToken token)
        {
            WorkBitmap snapshot = frame == null ? null : (WorkBitmap)frame.Clone();
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)delegate
            {
                using (snapshot)
                {
                    if (running == null || token.IsCancellationRequested) return;
                    string detail = "";
                    if (snapshot != null)
                    {
                        try { card.LastScreenshot = store.SaveScreenshot(card.InstanceId, snapshot); }
                        catch (Exception error) { detail = "Снимок не сохранён. " + error.Message; }
                    }
                    SetStage(card, stateText, detail);
                }
            });
        }

        private void Halt()
        {
            if (running != null) running.Cancel();
        }

        private IntPtr HotkeyHook(IntPtr window, int message, IntPtr code, IntPtr other, ref bool handled)
        {
            if (message == WmHotkey && code.ToInt32() == StopHotkeyId) { Halt(); handled = true; }
            return IntPtr.Zero;
        }

        private PlayerInstance Player(string id) { return players.FirstOrDefault(player => player.InstanceId == id); }

        private void SetStage(FarmCard device, string value, string more)
        {
            currentOperations.Add(device);
            device.LastOperation = value;
            device.LastDetail = more ?? "";
            device.LastUpdateUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            Save();
            DrawCards();
            if (ReferenceEquals(device, selection)) ShowOperation();
        }

        private void SaveEditor()
        {
            if (loadingEditor || selection == null) return;
            FarmOptions options = selection.Options.Copy();
            options.Batch = Parse(batch.Text, "Размер партии");
            options.Price = Parse(price.Text, "Цена партии");
            options.Reserve = Parse(reserve.Text, "Запас");
            options.Validate(1);
            if (options.Batch == selection.Options.Batch && options.Price == selection.Options.Price &&
                options.Reserve == selection.Options.Reserve) return;
            selection.Options = options;
            Save();
        }

        private void SaveEditorQuietly()
        {
            try { SaveEditor(); }
            catch (Exception error) { SetDetail(error.Message); }
        }

        private static int Parse(string text, string label)
        {
            int value;
            if (!Int32.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                throw new CycleStop(label + " должен быть указан числом.");
            return value;
        }

        private void Save()
        {
            store.Save(state);
        }

        private void Do(Action operation)
        {
            try { operation(); }
            catch (Exception error)
            {
                if (selection != null) SetStage(selection, "Ошибка", error.Message);
                else SetDetail(error.Message);
            }
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    }
}
