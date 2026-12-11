namespace VeOps.Core.Entities;

/// <summary>Which occurrence of a weekday in a month a series of sessions names ("the 3rd Tuesday").</summary>
public enum RecurrenceOrdinal
{
    First = 1,
    Second = 2,
    Third = 3,
    Fourth = 4,

    /// <summary>The last one of the month — the fourth or the fifth, whichever is last.</summary>
    Last = 5
}
