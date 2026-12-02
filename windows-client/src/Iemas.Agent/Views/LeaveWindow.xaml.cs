using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Iemas.Agent.Models;
using Iemas.Agent.Services;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;

namespace Iemas.Agent.Views;

/// <summary>
/// "File a leave" from the tray menu: the employee says when they will be away. The server applies it straight away
/// and tells their supervisor with a pop-up and an email. Their own current and coming leaves are listed, and can be
/// withdrawn (or ended early when they are back).
/// </summary>
public partial class LeaveWindow : Window
{
    private readonly Func<Task<ApiResult<List<LeaveDto>>>> _list;
    private readonly Func<FileLeaveRequest, Task<ApiResult<LeaveDto>>> _file;
    private readonly Func<Guid, Task<ApiResult<bool>>> _cancel;

    public LeaveWindow(Func<Task<ApiResult<List<LeaveDto>>>> list, Func<FileLeaveRequest, Task<ApiResult<LeaveDto>>> file, Func<Guid, Task<ApiResult<bool>>> cancel)
    {
        InitializeComponent();
        _list = list;
        _file = file;
        _cancel = cancel;
        FromDate.DisplayDateStart = DateTime.Today;
        ToDate.DisplayDateStart = DateTime.Today;
        FromDate.SelectedDate = DateTime.Today;
        ToDate.SelectedDate = DateTime.Today;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private void FromDate_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (FromDate.SelectedDate is not DateTime from) return;
        ToDate.DisplayDateStart = from;
        if (ToDate.SelectedDate is not DateTime to || to < from) ToDate.SelectedDate = from;
    }

    private void ReasonBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (OtherReason is null) return;
        OtherReason.Visibility = SelectedReason() == "Other" ? Visibility.Visible : Visibility.Collapsed;
    }

    private string SelectedReason() => (ReasonBox.SelectedItem as ComboBoxItem)?.Content as string ?? "Leave";

    private async void File_Click(object sender, RoutedEventArgs e)
    {
        if (FromDate.SelectedDate is not DateTime from || ToDate.SelectedDate is not DateTime to)
        {
            Show("Choose the first and the last day you will be away.", error: true);
            return;
        }
        var reason = SelectedReason();
        if (reason == "Other") reason = string.IsNullOrWhiteSpace(OtherReason.Text) ? "Other" : OtherReason.Text.Trim();

        FileButton.IsEnabled = false;
        try
        {
            var result = await _file(new FileLeaveRequest(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to), reason));
            if (result.Succeeded)
            {
                Show($"Filed: {reason}, {Range(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to))}. Your supervisor has been told.", error: false);
                await RefreshAsync();
            }
            else
            {
                Show(result.Error ?? "The leave could not be filed.", error: true);
            }
        }
        finally
        {
            FileButton.IsEnabled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private async Task RefreshAsync()
    {
        var result = await _list();
        LeavesPanel.Children.Clear();
        var leaves = result.Succeeded ? result.Value ?? new List<LeaveDto>() : new List<LeaveDto>();
        NoLeavesText.Text = result.Succeeded ? "None filed." : $"Could not load your leaves: {result.Error}";
        NoLeavesText.Visibility = leaves.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var leave in leaves)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var text = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Text = $"{Range(leave.StartDate, leave.EndDate)} · {leave.Reason}"
                    + (leave.State == "Now" ? "  (away now)" : "")
                    + (leave.CoverName is null ? "" : $" · covered by {leave.CoverName}"),
            };
            var withdraw = new Button
            {
                Content = leave.State == "Now" ? "I'm back" : "Withdraw",
                Style = (Style)FindResource("Btn"),
                Margin = new Thickness(8, 0, 0, 0),
                ToolTip = leave.State == "Now" ? "End this leave now: you are back at work." : "Cancel this leave. Your supervisor is told.",
            };
            var id = leave.Id;
            withdraw.Click += async (_, _) =>
            {
                withdraw.IsEnabled = false;
                var cancel = await _cancel(id);
                if (cancel.Succeeded) Show("Done. Your supervisor has been told.", error: false);
                else Show(cancel.Error ?? "Could not change that leave.", error: true);
                await RefreshAsync();
            };
            Grid.SetColumn(withdraw, 1);
            row.Children.Add(text);
            row.Children.Add(withdraw);
            LeavesPanel.Children.Add(row);
        }
    }

    private void Show(string message, bool error)
    {
        StatusText.Text = message;
        StatusText.Foreground = new SolidColorBrush(error ? Color.FromRgb(0xB9, 0x1C, 0x1C) : Color.FromRgb(0x04, 0x78, 0x57));
        StatusText.Visibility = Visibility.Visible;
    }

    private static string Range(DateOnly from, DateOnly to)
    {
        string Day(DateOnly d) => d.ToString("ddd d MMM", CultureInfo.InvariantCulture);
        return from == to ? Day(from) : $"{Day(from)} – {Day(to)}";
    }
}
