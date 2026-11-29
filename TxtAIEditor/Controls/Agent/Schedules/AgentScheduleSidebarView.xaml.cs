using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    public sealed record AgentScheduleRow(Guid Id, string Title, string Next, string Status, string Detail);

    public sealed partial class AgentScheduleSidebarView : UserControl
    {
        private Func<string, string, string> _getString = (_, fallback) => fallback;
        private AgentScheduleService? _service;
        private AgentController? _agent;
        private WindowId _windowId;
        private bool _dialogOpen;
        private string? _validationError;

        public AgentScheduleSidebarView()
        {
            InitializeComponent();
        }

        internal Grid Root => RootGrid;

        internal void Connect(AgentScheduleService service, AgentController agent, WindowId windowId)
        {
            _service = service;
            _agent = agent;
            _windowId = windowId;
            _service.Changed += Refresh;
            Refresh();
        }

        internal void Disconnect()
        {
            if (_service != null)
            {
                _service.Changed -= Refresh;
            }
            _service = null;
            _agent = null;
        }

        internal void Localize(Func<string, string, string> getString)
        {
            _getString = getString;
            HeaderText.Text = getString("AgentScheduleTitle", "예약");
            EmptyText.Text = getString("AgentScheduleEmpty", "등록된 예약이 없습니다.");
            NameButton(AddButton, getString("AgentScheduleAdd", "예약 추가"));
            NameButton(EditButton, getString("AgentScheduleEdit", "예약 편집"));
            NameButton(DeleteButton, getString("AgentScheduleDelete", "예약 삭제"));
            Refresh();
        }

        private AgentSchedule? Selected => ScheduleList.SelectedItem is AgentScheduleRow row
            ? _service?.Schedules.FirstOrDefault(item => item.Id == row.Id)
            : null;

        private void Refresh()
        {
            Guid? selectedId = (ScheduleList.SelectedItem as AgentScheduleRow)?.Id;
            var rows = _service?.Schedules
                .OrderByDescending(item => item.Enabled)
                .ThenBy(item => item.NextRun)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(CreateRow).ToArray() ?? [];
            ScheduleList.ItemsSource = rows;
            ScheduleList.SelectedItem = rows.FirstOrDefault(row => row.Id == selectedId);
            EmptyText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            string? error = _service?.StorageError is { } storageError
                ? string.Format(_getString("AgentScheduleStorageError", "예약 저장소에 접근할 수 없습니다. {0}"), storageError)
                : _validationError;
            ErrorText.Text = error ?? string.Empty;
            ErrorText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
            UpdateButtons();
        }

        private AgentScheduleRow CreateRow(AgentSchedule schedule)
        {
            string next = schedule.Enabled && schedule.NextRun is { } nextRun
                ? string.Format(_getString("AgentScheduleNext", "다음 실행 {0}"), nextRun.ToString("g", CultureInfo.CurrentCulture))
                : schedule.NextRun != null ? _getString("AgentSchedulePaused", "일시 중지")
                : RepeatLabel(schedule.Repeat, _getString);
            string status = schedule.Status switch
            {
                AgentScheduleStatus.Running => _getString("AgentScheduleRunning", "실행 중"),
                AgentScheduleStatus.Completed => _getString("AgentScheduleCompleted", "완료"),
                AgentScheduleStatus.Failed => _getString("AgentScheduleFailed", "실패"),
                AgentScheduleStatus.Stopped => _getString("AgentScheduleStopped", "사용자가 중단함"),
                AgentScheduleStatus.Interrupted => _getString("AgentScheduleInterrupted", "실행이 중단됨"),
                _ => RepeatLabel(schedule.Repeat, _getString)
            };
            if (schedule.LastRun is { } lastRun)
            {
                status = string.Format(_getString("AgentScheduleLast", "최근 실행 {0} · {1}"),
                    lastRun.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), status);
            }
            string detail = string.IsNullOrEmpty(schedule.RunError)
                ? schedule.Workspace : $"{schedule.Workspace}\n{schedule.RunError}";
            return new(schedule.Id, schedule.Title, next, status, detail);
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

        private void UpdateButtons()
        {
            var selected = Selected;
            bool canEdit = _service?.CanEdit == true && !_dialogOpen;
            AddButton.IsEnabled = canEdit;
            EditButton.IsEnabled = DeleteButton.IsEnabled = canEdit && selected != null;
            ToggleButton.IsEnabled = canEdit && (selected?.NextRun != null || selected?.Enabled == true);
            bool pause = selected?.Enabled == true;
            ToggleIcon.Glyph = pause ? "\uE769" : "\uE768";
            NameButton(ToggleButton, pause ? _getString("AgentSchedulePause", "일시 중지")
                : _getString("AgentScheduleResume", "재개"));
        }

        private async void OnEditClick(object sender, RoutedEventArgs e)
        {
            if (_dialogOpen || _service is not { } service || _agent is not { } agent || XamlRoot == null)
            {
                return;
            }
            var schedule = ReferenceEquals(sender, AddButton) ? null : Selected;
            _dialogOpen = true;
            _validationError = null;
            UpdateButtons();
            try
            {
                var items = await agent.GetChatCommandItemsAsync();
                if (_service == service)
                {
                    var editor = new AgentScheduleEditor(_getString, _windowId, ShowThemedDialogAsync);
                    await editor.ShowAsync(schedule, agent.ScheduleWorkspace, items, service);
                }
            }
            catch (Exception ex)
            {
                ReportError(ex);
            }
            finally
            {
                _dialogOpen = false;
                Refresh();
            }
        }

        private void OnToggleClick(object sender, RoutedEventArgs e)
        {
            if (_service is not { } service || Selected is not { } schedule)
            {
                return;
            }
            bool enabled = !schedule.Enabled;
            DateTime? next = enabled ? schedule.NextOccurrence(DateTime.Now) : schedule.NextRun;
            if (enabled && next == null)
            {
                _validationError = _getString("AgentScheduleFutureTime", "미래의 실행 시간을 선택해 주세요.");
                Refresh();
                return;
            }
            _validationError = null;
            service.Save(schedule with { Enabled = enabled, NextRun = next });
        }

        private async void OnDeleteClick(object sender, RoutedEventArgs e)
        {
            if (_dialogOpen || _service is not { } service || Selected is not { } schedule || XamlRoot == null)
            {
                return;
            }
            _dialogOpen = true;
            _validationError = null;
            UpdateButtons();
            try
            {
                var dialog = new ContentDialog
                {
                    Title = _getString("AgentScheduleDelete", "예약 삭제"),
                    Content = new TextBlock
                    {
                        Text = string.Format(_getString("AgentScheduleConfirmDelete", "‘{0}’ 예약을 삭제할까요?"), schedule.Title),
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = _getString("CommonDelete", "삭제"),
                    CloseButtonText = _getString("CommonCancel", "취소"),
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowThemedDialogAsync(dialog) == ContentDialogResult.Primary && _service == service)
                {
                    service.Delete(schedule.Id);
                }
            }
            catch (Exception ex)
            {
                ReportError(ex);
            }
            finally
            {
                _dialogOpen = false;
                Refresh();
            }
        }

        private async Task<ContentDialogResult> ShowThemedDialogAsync(ContentDialog dialog)
        {
            dialog.XamlRoot = XamlRoot;
            dialog.RequestedTheme = ActualTheme;
            void SyncTheme(FrameworkElement sender, object args) => dialog.RequestedTheme = sender.ActualTheme;

            ActualThemeChanged += SyncTheme;
            try
            {
                return await dialog.ShowAsync();
            }
            finally
            {
                ActualThemeChanged -= SyncTheme;
            }
        }

        private void ReportError(Exception ex)
        {
            AppErrorHandler.Report(ex);
            _validationError = ex.Message;
        }

        private static void NameButton(Button button, string name)
        {
            ToolTipService.SetToolTip(button, name);
            AutomationProperties.SetName(button, name);
        }

        internal static string RepeatLabel(AgentScheduleRepeat repeat, Func<string, string, string> getString) => repeat switch
        {
            AgentScheduleRepeat.Daily => getString("AgentScheduleDaily", "매일"),
            AgentScheduleRepeat.Weekdays => getString("AgentScheduleWeekdays", "평일"),
            AgentScheduleRepeat.Weekly => getString("AgentScheduleWeekly", "매주"),
            AgentScheduleRepeat.Monthly => getString("AgentScheduleMonthly", "매월"),
            _ => getString("AgentScheduleOnce", "한 번")
        };
    }
}
