using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    internal sealed class AgentPreset
    {
        public string Name { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
    }

    internal sealed class AgentPresetController
    {
        private readonly AgentPane _agentPane;
        private readonly Action<object> _initializePickerWindow;
        private readonly Action<string, string> _showError;
        private readonly Func<string, string, string> _getString;
        private readonly Action _contextChanged;
        private readonly Action? _beforeDialog;
        private readonly Action? _afterDialog;
        private readonly PresetStore<AgentPreset> _presetStore;
        private readonly System.Threading.SemaphoreSlim _presetEdits = new(1, 1);
        private Task<bool>? _presetLoad;
        private List<AgentPreset> _presets = new();
        private readonly AgentSessionSelectionContext _selections;
        private HashSet<string> _selectedPresetNames => _selections.Current.Presets;

        public AgentPresetController(
            AgentPane agentPane,
            AgentSessionSelectionContext selections,
            Action<object> initializePickerWindow,
            Action<string, string> showError,
            Func<string, string, string> getString,
            Action contextChanged,
            Action? beforeDialog,
            Action? afterDialog)
        {
            _agentPane = agentPane;
            _selections = selections;
            _initializePickerWindow = initializePickerWindow;
            _showError = showError;
            _getString = getString;
            _contextChanged = contextChanged;
            _beforeDialog = beforeDialog;
            _afterDialog = afterDialog;

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string settingsDir = Path.Combine(userProfile, ".TxtAIEditor");
            _presetStore = new(Path.Combine(settingsDir, "agent-presets.json"),
                item => !string.IsNullOrWhiteSpace(item.Name) && item.Content != null);
        }

        public Task LoadAsync() => _presetLoad ??= LoadPresetDataAsync();

        private async Task<bool> LoadPresetDataAsync()
        {
            try
            {
                var result = await _presetStore.LoadAsync();
                _presets = result.Items;
                UpdateUI();
                if (result.Recovered)
                    _showError(_getString("PresetRecoveryTitle", "Preset recovery"), _getString("PresetRecoveryMessage", "Loaded previous presets."));
                return true;
            }
            catch (Exception ex)
            {
                _showError(_getString("PresetStorageError", "Preset error"), ex.Message);
                return false;
            }
        }

        private async Task RunPresetEditAsync(Func<List<AgentPreset>, Task> edit)
        {
            await _presetEdits.WaitAsync();
            try
            {
                if (!await (_presetLoad ??= LoadPresetDataAsync()))
                {
                    _presetLoad = null;
                    return;
                }
                var draft = _presets.Select(p => new AgentPreset
                {
                    Name = p.Name, Content = p.Content
                }).ToList();
                await edit(draft);
            }
            catch (Exception ex)
            {
                _showError(_getString("PresetStorageError", "Preset error"), ex.Message);
            }
            finally { _presetEdits.Release(); }
        }

        public string BuildInstructionDisplay(string userInstruction)
        {
            string presetLabel = GetSelectedPresetLabel();
            if (string.IsNullOrEmpty(presetLabel))
            {
                return userInstruction;
            }

            if (string.IsNullOrWhiteSpace(userInstruction))
            {
                return $"[{presetLabel}]";
            }

            return $"[{presetLabel}] {userInstruction}";
        }

        public string BuildAgentInstruction(string userInstruction)
        {
            string presetSection = BuildSelectedPresetSection();
            if (string.IsNullOrWhiteSpace(presetSection))
            {
                return userInstruction;
            }

            var builder = new StringBuilder();
            builder.AppendLine(presetSection);

            if (!string.IsNullOrWhiteSpace(userInstruction))
            {
                builder.AppendLine();
                builder.AppendLine("[User Prompt]:");
                builder.Append(userInstruction);
            }

            return builder.ToString().Trim();
        }

        public string BuildSelectedPresetSection()
        {
            var selectedPresets = GetSelectedPresets();
            if (selectedPresets.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine("[Agent persona/instruction presets]");
            foreach (var preset in selectedPresets)
            {
                builder.AppendLine($"## {preset.Name}");
                builder.AppendLine(preset.Content);
                builder.AppendLine();
            }

            return builder.ToString().Trim();
        }

        public string GetSelectedPresetLabel()
        {
            return string.Join(", ", GetSelectedPresets().Select(p => p.Name));
        }

        public Task AddPresetAsync() =>
            RunPresetEditAsync(AddPresetAsyncCore);

        private async Task AddPresetAsyncCore(List<AgentPreset> draft)
        {
            var nameBox = CreateNameBox();
            var contentBox = CreateContentBox();
            var stack = CreateDialogContent(nameBox, contentBox);

            var dialog = new ContentDialog
            {
                Title = _getString("AgentPresetAddText", "프리셋 추가"),
                Content = stack,
                PrimaryButtonText = _getString("AgentPresetSaveAddButton", "추가"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            string presetName = nameBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(presetName))
            {
                _showError(_getString("AgentPresetNameEmptyTitle", "프리셋 추가 오류"), _getString("AgentPresetNameEmptyMessage", "프리셋 이름을 입력해주세요."));
                return;
            }

            var existing = draft.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
            if (existing != null && !await ConfirmOverwriteAsync())
            {
                return;
            }

            if (existing != null)
            {
                draft.Remove(existing);
            }

            draft.Add(new AgentPreset
            {
                Name = presetName,
                Content = PresetTextBox.NormalizePresetContent(contentBox.Text)
            });
            await SavePresetsAsync(draft);
        }

        public async Task ExportPresetsAsync()
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "agent-presets.json"
            };
            _initializePickerWindow(picker);
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });

            var file = await picker.PickSaveFileAsync();
            if (file == null)
            {
                return;
            }

            try
            {
                string json = JsonSerializer.Serialize(_presets, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(file.Path, json);
            }
            catch (Exception ex)
            {
                _showError(
                    _getString("PresetExportErrorTitle", "프리셋 내보내기 오류"),
                    string.Format(_getString("PresetExportErrorMessage", "프리셋을 내보내는 중 오류가 발생했습니다: {0}"), ex.Message));
            }
        }

        public Task ImportPresetsAsync() =>
            RunPresetEditAsync(ImportPresetsAsyncCore);

        private async Task ImportPresetsAsyncCore(List<AgentPreset> draft)
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            _initializePickerWindow(picker);
            picker.FileTypeFilter.Add(".json");

            var file = await picker.PickSingleFileAsync();
            if (file == null)
            {
                return;
            }

            try
            {
                string json = await File.ReadAllTextAsync(file.Path);
                var imported = JsonSerializer.Deserialize<List<AgentPreset>>(json);
                if (imported == null)
                {
                    throw new InvalidDataException(_getString("PresetImportInvalidFile", "가져올 수 있는 프리셋 JSON이 아닙니다."));
                }

                foreach (var item in imported.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
                {
                    string name = item.Name.Trim();
                    string content = PresetTextBox.NormalizePresetContent(item.Content);
                    var existing = draft.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.Name = name;
                        existing.Content = content;
                    }
                    else
                    {
                        draft.Add(new AgentPreset
                        {
                            Name = name,
                            Content = content
                        });
                    }
                }

                await SavePresetsAsync(draft);
            }
            catch (Exception ex)
            {
                _showError(
                    _getString("PresetImportErrorTitle", "프리셋 가져오기 오류"),
                    string.Format(_getString("PresetImportErrorMessage", "프리셋을 가져오는 중 오류가 발생했습니다: {0}"), ex.Message));
            }
        }

        public Task EditPresetAsync(string presetName) =>
            RunPresetEditAsync(draft => EditPresetAsyncCore(draft, presetName));

        private async Task EditPresetAsyncCore(List<AgentPreset> draft, string presetName)
        {
            var preset = draft.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
            {
                return;
            }

            var nameBox = CreateNameBox(preset.Name);
            var contentBox = CreateContentBox(preset.Content);
            var stack = CreateDialogContent(nameBox, contentBox);

            var dialog = new ContentDialog
            {
                Title = _getString("AgentPresetEditTitle", "프리셋 수정"),
                Content = stack,
                PrimaryButtonText = _getString("AgentPresetEditSaveButton", "저장"),
                CloseButtonText = _getString("AgentPresetSaveCancelButton", "취소"),
                DefaultButton = ContentDialogButton.None,
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var result = await ShowDialogAsync(dialog);
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            string newName = nameBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(newName))
            {
                _showError(_getString("AgentPresetNameEmptyTitle", "프리셋 수정 오류"), _getString("AgentPresetNameEmptyMessage", "프리셋 이름을 입력해주세요."));
                return;
            }

            string? overwritten = null;
            if (!newName.Equals(presetName, StringComparison.OrdinalIgnoreCase))
            {
                var existing = draft.FirstOrDefault(p => p.Name.Equals(newName, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    if (!await ConfirmOverwriteAsync())
                    {
                        return;
                    }

                    draft.Remove(existing);
                    overwritten = existing.Name;
                }
            }

            var selected = _selectedPresetNames;
            preset.Name = newName;
            preset.Content = PresetTextBox.NormalizePresetContent(contentBox.Text);
            await SavePresetsAsync(draft, () =>
            {
                if (overwritten != null) selected.Remove(overwritten);
                if (selected.Remove(presetName)) selected.Add(newName);
            });
        }

        public Task DeletePresetAsync(string presetName) =>
            RunPresetEditAsync(draft => DeletePresetAsyncCore(draft, presetName));

        private async Task DeletePresetAsyncCore(List<AgentPreset> draft, string presetName)
        {
            var preset = draft.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
            if (preset == null)
            {
                return;
            }

            draft.Remove(preset);
            var selected = _selectedPresetNames;
            await SavePresetsAsync(draft, () => selected.Remove(preset.Name));
        }

        public void TogglePreset(string presetName)
        {
            if (FindPreset(presetName) == null)
            {
                return;
            }

            if (!_selectedPresetNames.Add(presetName))
            {
                _selectedPresetNames.Remove(presetName);
            }

            UpdateUI();
        }

        internal IReadOnlyList<(string Name, bool Active)> GetPresetStateSnapshot()
        {
            return _presets
                .Select(preset => (preset.Name, _selectedPresetNames.Contains(preset.Name)))
                .ToList();
        }

        internal bool SetPresetActive(string presetName, bool active)
        {
            AgentPreset? preset = FindPreset(presetName);
            if (preset == null)
            {
                return false;
            }

            bool changed = active ? _selectedPresetNames.Add(preset.Name) : _selectedPresetNames.Remove(preset.Name);
            if (changed)
            {
                UpdateUI();
            }

            return true;
        }

        public void RemoveSelectedPreset(string presetName)
        {
            _selectedPresetNames.Remove(presetName);
            UpdateUI();
        }

        public void ClearSelectedPresets()
        {
            _selectedPresetNames.Clear();
            UpdateUI();
        }

        private List<AgentPreset> GetSelectedPresets()
        {
            return _presets
                .Where(p => _selectedPresetNames.Contains(p.Name))
                .ToList();
        }

        private AgentPreset? FindPreset(string name)
        {
            return _presets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        private async Task SavePresetsAsync(List<AgentPreset> draft, Action? updateSelection = null)
        {
            await _presetStore.SaveAsync(draft);
            _presets = draft;
            updateSelection?.Invoke();
            UpdateUI();
        }

        public void RefreshSelection() => UpdateUI();

        private void UpdateUI()
        {
            var presetNames = _presets.Select(p => p.Name).ToList();

            void ApplyUI()
            {
                _agentPane.UpdateAgentPresetsMenu(presetNames, _selections.Visible.Presets.ToList(), _getString);
                QueueContextChanged();
            }

            var dispatcher = _agentPane.DispatcherQueue;
            if (dispatcher?.HasThreadAccess == true)
            {
                ApplyUI();
                return;
            }

            if (dispatcher?.TryEnqueue(ApplyUI) == true)
            {
                return;
            }

            ApplyUI();
        }

        private void QueueContextChanged()
        {
            var dispatcher = _agentPane.DispatcherQueue;
            if (dispatcher?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _contextChanged()) == true)
            {
                return;
            }

            _contextChanged();
        }

        private TextBox CreateNameBox(string text = "")
        {
            return new TextBox
            {
                PlaceholderText = _getString("AgentPresetSavePlaceholder", "프리셋 이름 입력..."),
                Text = text,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                IsSpellCheckEnabled = false,
                IsTextPredictionEnabled = false,
                FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        private TextBox CreateContentBox(string text = "")
        {
            var contentBox = new TextBox
            {
                PlaceholderText = _getString("AgentPresetContentPlaceholder", "페르소나/지침 내용..."),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 280,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontFamily = new FontFamily("Consolas, Segoe UI, Malgun Gothic")
            };
            contentBox.Text = PresetTextBox.NormalizeTextBoxLineEndings(text);
            ScrollViewer.SetVerticalScrollMode(contentBox, ScrollMode.Enabled);
            ScrollViewer.SetVerticalScrollBarVisibility(contentBox, ScrollBarVisibility.Auto);
            return contentBox;
        }

        private StackPanel CreateDialogContent(TextBox nameBox, TextBox contentBox)
        {
            var stack = new StackPanel { Spacing = 10, Width = 400 };
            stack.Children.Add(new TextBlock { Text = _getString("AgentPresetSaveLabel", "프리셋 이름") });
            stack.Children.Add(nameBox);
            stack.Children.Add(new TextBlock { Text = _getString("AgentPresetContentLabel", "페르소나/지침") });
            stack.Children.Add(contentBox);
            return stack;
        }

        private async Task<bool> ConfirmOverwriteAsync()
        {
            var confirmDialog = new ContentDialog
            {
                Title = _getString("AgentPresetDuplicateTitle", "프리셋 중복"),
                Content = _getString("AgentPresetDuplicateMessage", "이미 동일한 이름의 프리셋이 존재합니다. 덮어쓰시겠습니까?"),
                PrimaryButtonText = _getString("Yes", "예"),
                CloseButtonText = _getString("No", "아니오"),
                XamlRoot = _agentPane.XamlRoot,
                RequestedTheme = _agentPane.ActualTheme
            };

            var confirmResult = await ShowDialogAsync(confirmDialog);
            return confirmResult == ContentDialogResult.Primary;
        }

        private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
        {
            _beforeDialog?.Invoke();
            try
            {
                return await dialog.ShowAsync();
            }
            finally
            {
                _afterDialog?.Invoke();
            }
        }
    }
}
