using System.Windows;
using System.Windows.Input;
using System.Windows.Shell;
using QingDesk.Models;
using QingDesk.Native;
using QingDesk.Services;

namespace QingDesk.Dialogs;

public partial class CityDialog : Window
{
    private CancellationTokenSource? _search;
    internal CityCandidate? SelectedCity { get; private set; }

    public CityDialog(string currentCity)
    {
        InitializeComponent();
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(-1),
            UseAeroCaptionButtons = false
        });
        QueryBox.Text = currentCity;
        QueryBox.TextChanged += (_, _) =>
        {
            _search?.Cancel();
            ResultList.ItemsSource = null;
            StatusHint.Text = "输入城市名后按回车搜索";
            StatusHint.Visibility = Visibility.Visible;
        };
        Closed += (_, _) => _search?.Cancel();
        ResultList.SelectionChanged += (_, _) => ConfirmBtn.IsEnabled = ResultList.SelectedItem is CityCandidate;
        Loaded += (_, _) =>
        {
            QueryBox.Focus();
            QueryBox.SelectAll();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DesktopInterop.ApplyLightAcrylicGlass(this, abgrTint: 0xD8F7F9FC, rounded: true, subtleBorder: true);
    }

    internal async Task DoSearchAsync(Func<string, CancellationToken, Task<List<CityCandidate>>> search)
    {
        var q = QueryBox.Text.Trim();
        if (string.IsNullOrEmpty(q)) return;

        _search?.Cancel();
        using var request = new CancellationTokenSource();
        _search = request;
        try
        {
            StatusHint.Text = "正在搜索...";
            StatusHint.Visibility = Visibility.Visible;
            ResultList.ItemsSource = null;

            var items = await search(q, request.Token);
            if (request.IsCancellationRequested || _search != request) return;
            ResultList.ItemsSource = items;
            if (items.Count == 0)
                StatusHint.Text = "未找到匹配城市，请尝试中文市名或拼音";
            else
            {
                StatusHint.Visibility = Visibility.Collapsed;
                ResultList.SelectedIndex = 0;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_search == request) _search = null; }
    }

    private void Search_Click(object sender, RoutedEventArgs e) => _ = DoSearchAsync(WeatherService.SearchCitiesAsync);

    private void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = DoSearchAsync(WeatherService.SearchCitiesAsync);
            e.Handled = true;
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => AcceptSelection();
    private void ResultList_DoubleClick(object sender, MouseButtonEventArgs e) => AcceptSelection();

    private void AcceptSelection()
    {
        if (ResultList.SelectedItem is CityCandidate c)
        {
            SelectedCity = c;
            DialogResult = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) DialogResult = false;
    }
}
