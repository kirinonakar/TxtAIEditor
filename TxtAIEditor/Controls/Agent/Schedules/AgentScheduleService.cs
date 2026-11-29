using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using TxtAIEditor.Core.Services;

namespace TxtAIEditor.Controls
{
    // One service per app. The dispatcher owns both schedule changes and dispatch.
    internal sealed class AgentScheduleService
    {
        private readonly string _filePath = Path.Combine(AgentSkillDirectories.UserSettingsDirectory, "agent-schedules.json");
        private readonly HashSet<Guid> _running = new();
        private List<AgentSchedule> _schedules = [];
        private DispatcherQueueTimer? _timer;
        private bool _loaded;

        public IReadOnlyList<AgentSchedule> Schedules => _schedules;
        public string? StorageError { get; private set; }
        public bool CanEdit => _loaded;
        public event Action? Changed;

        public void Start(DispatcherQueue dispatcher, Func<Func<AgentSchedule, Task<AgentScheduleResult>>?> getRunner)
        {
            if (_timer != null)
            {
                return;
            }

            try
            {
                if (File.Exists(_filePath))
                {
                    _schedules = JsonSerializer.Deserialize<List<AgentSchedule>>(File.ReadAllText(_filePath))
                        ?? throw new JsonException();
                    _schedules = _schedules.Select(schedule => schedule.Status == AgentScheduleStatus.Running
                        ? schedule with { Status = AgentScheduleStatus.Interrupted }
                        : schedule).ToList();
                }
                _loaded = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                SetStorageError(ex);
            }

            if (_loaded)
            {
                _timer = dispatcher.CreateTimer();
                _timer.Interval = TimeSpan.FromSeconds(2);
                _timer.Tick += (_, _) =>
                {
                    if (getRunner() is { } run)
                    {
                        DispatchDue(run);
                    }
                };
                _timer.Start();
            }
            Changed?.Invoke();
        }

        public bool Save(AgentSchedule schedule)
        {
            var schedules = _schedules.ToList();
            int index = schedules.FindIndex(item => item.Id == schedule.Id);
            if (index >= 0)
            {
                var previous = schedules[index];
                schedules[index] = schedule with
                {
                    LastRun = previous.LastRun,
                    Status = previous.Status,
                    RunError = previous.RunError
                };
            }
            else
            {
                schedules.Add(schedule);
            }
            return Commit(schedules);
        }

        public bool Delete(Guid id) => Commit(_schedules.Where(item => item.Id != id).ToList());

        private void DispatchDue(Func<AgentSchedule, Task<AgentScheduleResult>> run)
        {
            DateTime now = DateTime.Now;
            DateTimeOffset startedAt = DateTimeOffset.Now;
            foreach (var schedule in _schedules.Where(item => item.Enabled && item.NextRun <= now)
                .OrderBy(item => item.NextRun).ToArray())
            {
                if (_running.Contains(schedule.Id))
                {
                    continue;
                }

                // Persist the claim before launching so restarting cannot replay the same occurrence.
                DateTime? next = schedule.NextOccurrence(now.AddTicks(1));
                if (!Commit(_schedules.Select(item => item.Id == schedule.Id ? item with
                    {
                        Enabled = next.HasValue,
                        NextRun = next,
                        LastRun = startedAt,
                        Status = AgentScheduleStatus.Running,
                        RunError = null
                    } : item).ToList()))
                {
                    break;
                }

                _running.Add(schedule.Id);
                _ = RunAsync(schedule, run);
            }
        }

        private async Task RunAsync(AgentSchedule schedule, Func<AgentSchedule, Task<AgentScheduleResult>> run)
        {
            AgentScheduleResult result;
            try
            {
                result = await run(schedule);
            }
            catch (Exception ex)
            {
                AppErrorHandler.Report(ex);
                result = new(AgentScheduleStatus.Failed, ex.Message);
            }

            _running.Remove(schedule.Id);
            if (_schedules.Any(item => item.Id == schedule.Id))
            {
                var schedules = _schedules.Select(item => item.Id == schedule.Id
                    ? item with { Status = result.Status, RunError = result.Error }
                    : item).ToList();
                if (!Commit(schedules))
                {
                    // Keep the outcome visible and include it in the next successful write.
                    _schedules = schedules;
                    Changed?.Invoke();
                }
            }
        }

        private bool Commit(List<AgentSchedule> schedules)
        {
            if (!_loaded)
            {
                return false;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                string temporaryPath = _filePath + ".tmp";
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(schedules));
                File.Move(temporaryPath, _filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SetStorageError(ex);
                return false;
            }

            _schedules = schedules;
            StorageError = null;
            Changed?.Invoke();
            return true;
        }

        private void SetStorageError(Exception ex)
        {
            if (StorageError != ex.Message)
            {
                StorageError = ex.Message;
                AppErrorHandler.Report(ex);
                Changed?.Invoke();
            }
        }
    }
}
