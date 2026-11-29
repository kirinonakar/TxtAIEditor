using System;

namespace TxtAIEditor.Controls
{
    internal enum AgentScheduleRepeat { Once, Daily, Weekdays, Weekly, Monthly }
    internal enum AgentScheduleStatus { None, Running, Completed, Failed, Stopped, Interrupted }

    internal sealed record AgentSchedule
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public string Title { get; init; } = string.Empty;
        public string Workspace { get; init; } = string.Empty;
        public string Prompt { get; init; } = string.Empty;
        public DateTime StartsAt { get; init; }
        public AgentScheduleRepeat Repeat { get; init; }
        public string[] ItemIds { get; init; } = [];
        public bool Enabled { get; init; } = true;
        public DateTime? NextRun { get; init; }
        public DateTimeOffset? LastRun { get; init; }
        public AgentScheduleStatus Status { get; init; }
        public string? RunError { get; init; }

        public DateTime? NextOccurrence(DateTime atOrAfter)
        {
            if (Repeat == AgentScheduleRepeat.Once)
            {
                return StartsAt >= atOrAfter ? StartsAt : null;
            }

            DateTime earliest = StartsAt > atOrAfter ? StartsAt : atOrAfter;
            DateTime candidate = earliest.Date + StartsAt.TimeOfDay;
            if (Repeat == AgentScheduleRepeat.Monthly)
            {
                DateTime month = new(earliest.Year, earliest.Month, 1);
                DateTime InMonth(DateTime value) =>
                    value.AddDays(Math.Min(StartsAt.Day, DateTime.DaysInMonth(value.Year, value.Month)) - 1) + StartsAt.TimeOfDay;

                DateTime thisMonth = InMonth(month);
                return thisMonth >= earliest ? thisMonth : InMonth(month.AddMonths(1));
            }

            if (candidate < earliest)
            {
                candidate = candidate.AddDays(1);
            }

            if (Repeat == AgentScheduleRepeat.Weekly)
            {
                int days = ((int)StartsAt.DayOfWeek - (int)candidate.DayOfWeek + 7) % 7;
                return candidate.AddDays(days);
            }

            if (Repeat == AgentScheduleRepeat.Weekdays)
            {
                candidate = candidate.DayOfWeek switch
                {
                    DayOfWeek.Saturday => candidate.AddDays(2),
                    DayOfWeek.Sunday => candidate.AddDays(1),
                    _ => candidate
                };
            }
            return candidate;
        }
    }

    internal sealed record AgentScheduleResult(AgentScheduleStatus Status, string? Error = null);
}
