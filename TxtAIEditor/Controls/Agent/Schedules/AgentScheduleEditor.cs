using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentScheduleEditor(
        Func<string, string, string> getString,
        WindowId windowId,
        Func<ContentDialog, Task<ContentDialogResult>> showDialogAsync)
    {
        public async Task ShowAsync(AgentSchedule? original, string workspacePath,
            IReadOnlyList<AgentChatCommandItem> items, AgentScheduleService service)
        {
            DateTime now = DateTime.Now;
            DateTime start = original?.StartsAt ?? new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute).AddMinutes(1);
            var title = new TextBox
            {
                Header = getString("AgentScheduleName", "제목"),
                Text = original?.Title ?? string.Empty,
                MaxLength = 150
            };
            var workspace = new TextBox
            {
                Header = getString("AgentScheduleWorkspace", "워크스페이스"),
                Text = original?.Workspace ?? workspacePath
            };
            var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };

            void ShowError(string message)
            {
                error.Message = message;
                error.IsOpen = true;
                error.StartBringIntoView();
            }

            var browse = new Button
            {
                Content = getString("SettingsBrowseFolder", "폴더 찾아보기"),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            browse.Click += async (_, _) =>
            {
                try
                {
                    var picker = new FolderPicker(windowId);
                    if (Directory.Exists(workspace.Text))
                    {
                        picker.SuggestedFolder = workspace.Text;
                    }
                    if (await picker.PickSingleFolderAsync() is { } selected)
                    {
                        workspace.Text = selected.Path;
                    }
                }
                catch (Exception ex)
                {
                    AppErrorHandler.Report(ex);
                    ShowError(ex.Message);
                }
            };
            var workspaceRow = new Grid { ColumnSpacing = 8 };
            workspaceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            workspaceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            workspaceRow.Children.Add(workspace);
            Grid.SetColumn(browse, 1);
            workspaceRow.Children.Add(browse);

            var prompt = new TextBox
            {
                Header = getString("AgentSchedulePrompt", "프롬프트"),
                Text = original?.Prompt ?? string.Empty,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 112
            };
            var repeat = new ComboBox
            {
                Header = getString("AgentScheduleRepeat", "반복"),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            foreach (var value in Enum.GetValues<AgentScheduleRepeat>())
            {
                repeat.Items.Add(new ComboBoxItem { Content = AgentScheduleSidebarView.RepeatLabel(value, getString), Tag = value });
            }
            repeat.SelectedIndex = (int)(original?.Repeat ?? AgentScheduleRepeat.Once);
            var date = new CalendarDatePicker
            {
                Header = getString("AgentScheduleDate", "시작 날짜"),
                Date = new DateTimeOffset(start.Date),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var time = new TimePicker
            {
                Header = getString("AgentScheduleTime", "시간 (현지 시간)"),
                Time = start.TimeOfDay
            };
            var timing = new Grid { ColumnSpacing = 10, RowSpacing = 8 };
            timing.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            timing.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            timing.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumnSpan(repeat, 2);
            Grid.SetRow(date, 1);
            Grid.SetRow(time, 1);
            Grid.SetColumn(time, 1);
            timing.Children.Add(repeat);
            timing.Children.Add(date);
            timing.Children.Add(time);

            var form = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 8, 0) };
            form.Children.Add(title);
            form.Children.Add(workspaceRow);
            form.Children.Add(prompt);
            form.Children.Add(timing);
            form.Children.Add(new TextBlock
            {
                Text = getString("AgentScheduleItems", "활성화할 항목"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            var checks = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
            var selectedIds = new HashSet<string>(original?.ItemIds ?? [], StringComparer.OrdinalIgnoreCase);

            void AddChoices(string header, IEnumerable<AgentChatCommandItem> options)
            {
                var choices = new StackPanel { Spacing = 2 };
                bool hasSelected = false;
                foreach (var item in options.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    if (checks.ContainsKey(item.Id))
                    {
                        continue;
                    }
                    var check = new CheckBox
                    {
                        Content = new TextBlock { Text = item.Name, TextWrapping = TextWrapping.Wrap },
                        IsChecked = selectedIds.Contains(item.Id)
                    };
                    if (!string.IsNullOrWhiteSpace(item.Description))
                    {
                        ToolTipService.SetToolTip(check, item.Description);
                    }
                    checks.Add(item.Id, check);
                    choices.Children.Add(check);
                    hasSelected |= check.IsChecked == true;
                }
                if (choices.Children.Count == 0)
                {
                    choices.Children.Add(new TextBlock { Text = getString("AgentScheduleNoItems", "사용 가능한 항목이 없습니다.") });
                }
                form.Children.Add(new Expander
                {
                    Header = header,
                    Content = choices,
                    IsExpanded = hasSelected,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                });
            }

            AddChoices(getString("AgentSchedulePlugins", "플러그인"), items.Where(item => item.Category == "plugin"));
            AddChoices(getString("AgentScheduleMcp", "MCP"), items.Where(item => item.Category == "mcp"));
            AddChoices(getString("AgentScheduleSkills", "스킬"), items.Where(item => item.Category == "skill"));
            AddChoices(getString("AgentSchedulePresets", "프리셋"), items.Where(item => item.Category == "preset"));
            var unavailable = selectedIds.Where(id => !checks.ContainsKey(id)).ToArray();
            if (unavailable.Length > 0)
            {
                AddChoices(getString("AgentScheduleUnavailableItems", "사용할 수 없는 선택 항목"),
                    unavailable.Select(id => new AgentChatCommandItem(id, string.Empty, id, string.Empty, true)));
            }
            form.Children.Add(new TextBlock
            {
                Text = getString("AgentScheduleAppHint", "앱이나 트레이가 실행 중일 때 예약을 처리합니다. 앱을 다시 열면 놓친 예약을 한 번 실행합니다."),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });
            form.Children.Add(error);

            var dialog = new ContentDialog
            {
                Title = original == null ? getString("AgentScheduleAdd", "예약 추가") : getString("AgentScheduleEdit", "예약 편집"),
                Content = new ScrollViewer { MaxHeight = 510, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = form },
                PrimaryButtonText = getString("AgentPresetEditSaveButton", "저장"),
                CloseButtonText = getString("CommonCancel", "취소"),
                DefaultButton = ContentDialogButton.Primary
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                args.Cancel = true;
                if (string.IsNullOrWhiteSpace(title.Text) || string.IsNullOrWhiteSpace(prompt.Text) ||
                    date.Date is not { } day || repeat.SelectedItem is not ComboBoxItem { Tag: AgentScheduleRepeat recurrence })
                {
                    ShowError(getString("AgentScheduleRequired", "제목, 프롬프트, 시작 날짜와 반복을 입력해 주세요."));
                    return;
                }

                string path = workspace.Text.Trim();
                if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
                {
                    ShowError(getString("AgentScheduleWorkspaceRequired", "사용할 수 있는 로컬 폴더를 워크스페이스로 선택해 주세요."));
                    return;
                }

                if (unavailable.Any(id => checks[id].IsChecked == true))
                {
                    ShowError(getString("AgentScheduleUncheckMissingItems", "사용할 수 없는 항목은 선택을 해제해 주세요."));
                    return;
                }

                var schedule = (original ?? new AgentSchedule()) with
                {
                    Title = title.Text.Trim(),
                    Workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
                    Prompt = prompt.Text.Trim(),
                    StartsAt = day.Date + new TimeSpan(time.Time.Hours, time.Time.Minutes, 0),
                    Repeat = recurrence,
                    ItemIds = checks.Where(item => item.Value.IsChecked == true).Select(item => item.Key).ToArray()
                };
                DateTime? next = schedule.NextOccurrence(DateTime.Now);
                if (next == null)
                {
                    ShowError(getString("AgentScheduleFutureTime", "미래의 실행 시간을 선택해 주세요."));
                    return;
                }

                bool wasFinished = original is { NextRun: null, Enabled: false };
                if (service.Save(schedule with { NextRun = next, Enabled = schedule.Enabled || wasFinished }))
                {
                    args.Cancel = false;
                }
                else
                {
                    ShowError(string.Format(getString("AgentScheduleStorageError", "예약 저장소에 접근할 수 없습니다. {0}"), service.StorageError));
                }
            };
            await showDialogAsync(dialog);
        }
    }
}
