namespace Piper.Runtime;

/// <summary>
/// On a function: its code must do the same every time it runs on the same inputs, as a workflow's must, since it's
/// replayed from its history (the workflows plugin puts it on a workflow's body). The compiler follows what it calls, and
/// reports (PIP0513) what could differ between runs: the clock, random numbers, new GUIDs, threads, blocking, I/O. What's
/// passed to a <see cref="PiperEffectsAttribute"/> parameter (an activity) is left out, as it runs once and is recorded.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PiperDeterministicAttribute : Attribute;

/// <summary>
/// On a projection's handler (the data plugin's <c>projection</c> puts it there): run again on every event when its
/// view is rebuilt, so it must apply each the same way. The compiler reports (PIP0513) what could differ: the clock,
/// random numbers, new ids, flags, threads, and I/O other than its database, which it's there to change.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class PiperProjectedAttribute : Attribute;

/// <summary>
/// On a delegate parameter: the function given may have effects (read the clock, do I/O), as it's run once and its result
/// recorded, not replayed: a workflow's activity. Code a <see cref="PiperDeterministicAttribute"/> function passes here
/// isn't checked.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class PiperEffectsAttribute : Attribute;
