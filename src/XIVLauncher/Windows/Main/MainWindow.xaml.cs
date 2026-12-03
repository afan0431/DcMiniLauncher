using System.ComponentModel;
using System.Windows;
using Serilog;
using XIVLauncher.Account;
using XIVLauncher.Common.Http.Site;
using XIVLauncher.Login.WeGame;
using XIVLauncher.Windows.ViewModel.Main;
using XIVLauncher.Windows.ViewModel.Main.Flows;
using XIVLauncher.Xaml;

namespace XIVLauncher.Windows.Main;

/// <summary>
///     Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow
{
    internal MainWindowViewModel Model => (DataContext as MainWindowViewModel)!;

    /// <summary>不含注入选择那一列的窗口宽度, 与 MainWindow.xaml 的 Width 一致</summary>
    private const double BASE_WIDTH = 780;

    /// <summary>注入选择那一列占的宽度（控件 240 + 左边距 8 + 右留白）</summary>
    private const double INJECTION_OPTIONS_WIDTH = 260;

    private bool everShown;

    public MainWindow()
    {
        InitializeComponent();

        DataContext = new MainWindowViewModel(this);

        LoginCard.AccountListView.ContextMenu!.DataContext = Model.AccountSwitcher;

        Model.NewsFlow.HeadlinesUpdated += (announcements, topics) => Dispatcher.Invoke(() => NewsList.SetHeadlines(announcements, topics));
        Model.NewsFlow.NewsLoadFailed   += message => Dispatcher.Invoke(() => NewsList.ShowError(message));
        Model.NewsFlow.BannersUpdated   += bitmaps => Dispatcher.Invoke
        (() =>
            {
                NewsCarousel.UpdateBanners(bitmaps);
                NewsCarousel.StartRotation();
            }
        );
        Model.AccountFlow.LoginPasswordDisplay += password => LoginCard.LoginPassword.Password = password;

        Closed  += MainWindow_OnClosed;
        Closed  += Model.OnWindowClosed;
        Closing += Model.OnWindowClosing;

        // 注入选择那一列只在登录后出现, 窗口宽度跟着让位, 免得登录页右边空一块
        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsInjectionOptionsVisible))
                Dispatcher.Invoke(ApplyInjectionOptionsWidth);
        };
        StateChanged += (_, _) => UpdateBannerActivity();

        Model.Activate += () => Dispatcher.Invoke
        (() =>
            {
                Model.GameUpdateMonitor.QueueCheck();
                Model.NewsFlow.RefreshOnActivate();

                Show();
                Activate();

                if (WindowState != WindowState.Normal)
                    WindowState = WindowState.Normal;

                Focus();
            }
        );

        Model.Hide += () => Dispatcher.Invoke(HideMainWindow);

        Model.ShowSnackbar += message => Dispatcher.Invoke(() => CopySnackbar.MessageQueue?.Enqueue(message));

        Model.AccountFlow.RequestSwitchToCurrentAccount = () => Dispatcher.Invoke
        (() =>
            {
                if (Model.AccountManager.CurrentAccount is { } account)
                    SwitchAccount(account, false);
            }
        );

        // 订阅控件事件
        NewsCarousel.BannerClicked             += Model.NewsFlow.OpenBanner;
        NewsList.NewsClicked                   += Model.NewsFlow.OpenNews;
        NewsList.NewsCenterClicked             += Model.NewsFlow.OpenNewsCenter;
        LoginCard.SettingsRequested            += OnSettingsRequested;
        LoginCard.AccountSwitchRequested       += OnAccountSwitchRequested;
        LoginCard.AccountFieldCopyRequested    += OnAccountFieldCopyRequested;
        LoginCard.ClearCurrentAccountRequested += OnClearCurrentAccountRequested;

        NewsList.ShowLoading();

        Title += " v" + AppUtil.GetAssemblyVersion();
    }

    public async Task InitializeAsync()
    {
        StartupFlow.ApplyStartupDefaults();
        Model.NewsFlow.Start();

        if (App.Settings.GamePath?.Exists != true &&
            (!WeGamePathValidator.IsValidGameRoot(App.Settings.WeGamePath?.FullName) ||
             !WeGamePathValidator.IsValidSdologinDir(WeGamePathValidator.DeriveSdologinDir(App.Settings.WeGamePath!.FullName))))
        {
            var setup = new FirstTimeSetup();
            setup.ShowDialog();

            if (!setup.WasCompleted)
            {
                Environment.Exit(0);
                return;
            }

            Model.Settings.ReloadFromSettings();
        }

        Model.GameUpdateMonitor.Start();

        var startupFlow               = Model.StartupFlow;
        var shouldRestoreSavedSession = startupFlow.CanRestoreSavedSession;
        var startupTask               = Task.Run(startupFlow.RunStartupTasksAsync);
        if (shouldRestoreSavedSession)
            await startupTask;

        Log.Information("MainWindow initialized");

        Show();
        Activate();

        Model.StartupFlow.ShowCredTypeRecoveryMessage();

        everShown =  true;
        Activated += (_, _) => Model.GameUpdateMonitor.QueueCheck();
    }

    private void ApplyInjectionOptionsWidth() =>
        Width = Model.IsInjectionOptionsVisible ? BASE_WIDTH + INJECTION_OPTIONS_WIDTH : BASE_WIDTH;

    private void SwitchAccount(XIVAccount account, bool saveAsCurrent) =>
        SuppressAccountSelectionTracking(() => Model.AccountFlow.SwitchAccount(account, saveAsCurrent));

    private void OnAccountSwitchRequested
    (
        object?   sender,
        EventArgs e
    ) =>
        SuppressAccountSelectionTracking(Model.AccountFlow.SwitchAccountFromSwitcher);

    private void SuppressAccountSelectionTracking
    (
        Action switchAction
    )
    {
        LoginCard.SuppressAccountSelectionTracking = true;

        try
        {
            switchAction();
        }
        finally
        {
            LoginCard.SuppressAccountSelectionTracking = false;
        }
    }

    private void OnAccountFieldCopyRequested
    (
        object? sender,
        string  text
    ) =>
        Model.AccountFlow.CopyAccountField(text);

    private void OnClearCurrentAccountRequested
    (
        object?   sender,
        EventArgs e
    ) =>
        Model.AccountFlow.ClearCurrentAccount();

    private void OnSettingsRequested
    (
        object?   sender,
        EventArgs e
    )
    {
        var window = new SettingsWindow(Model.Settings)
        {
            Owner = this
        };

        window.ShowDialog();
    }

    protected override void OnSourceInitialized
    (
        EventArgs e
    )
    {
        base.OnSourceInitialized(e);

        try
        {
            PreserveWindowPosition.RestorePosition(this);

            // 与 MainWindow.xaml 的 Width/Height 保持一致
            Width  = BASE_WIDTH;
            Height = 588;

            ApplyInjectionOptionsWidth();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Couldn't restore window position");
        }
    }

    private void HideMainWindow() =>
        Hide();

    private void UpdateBannerActivity()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
            NewsCarousel.StartRotation();
        else
            NewsCarousel.SuspendRotation();
    }

    private void MainWindow_OnClosing
    (
        object          sender,
        CancelEventArgs e
    )
    {
        if (!everShown)
            return;

        try
        {
            PreserveWindowPosition.SaveWindowPosition(this);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Couldn't save window position");
        }
    }

    private void MainWindow_OnClosed
    (
        object?   sender,
        EventArgs e
    )
    {
        Model.NewsFlow.Stop();
        NewsCarousel.StopRotation();
    }
}
