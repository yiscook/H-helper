namespace HHelper.Core;

/// <summary>一次操作的结局。</summary>
public enum Outcome
{
    /// <summary>做完并生效。</summary>
    Done,
    /// <summary>演练: 流程走完, 没有写入。</summary>
    DryRun,
    /// <summary>做了一部分; 没有成功的部分在 <see cref="OpResult.Details"/> 里。</summary>
    Partial,
    /// <summary>没有做: 条件不满足, 原因在 <see cref="OpResult.Message"/> 里。</summary>
    Skipped,
    /// <summary>没有成功, 原因在 <see cref="OpResult.Message"/> 里。</summary>
    Failed,
}

/// <summary>一次操作的结果: 结局、给使用者看的一句话、若干条细节。带数据的看 <see cref="OpResult{T}"/>。</summary>
public record OpResult
{
    public required Outcome Outcome { get; init; }
    public required string Message { get; init; }

    /// <summary>没有成功的部分, 一条一项。</summary>
    public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();

    /// <summary>需要使用者知道的补充说明, 例如固件的性能模式为什么没有切换。Message 里已经带着同样的内容, 这一条是留着给要单独取用的调用方的。</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 失败的原始原因: 系统或底层给出的那句话, 没有整理过。Message 是给使用者看的版本, 这一项留给要自己写报告的调用方。
    /// 只有操作中途出了异常时才有。
    /// </summary>
    public string? Cause { get; init; }

    /// <summary>没有留下没做成的部分: 完成、演练与跳过都算。</summary>
    public bool Ok => Outcome is not (Outcome.Partial or Outcome.Failed);

    public static OpResult Of(Outcome outcome, string message, IReadOnlyList<string>? details = null, IReadOnlyList<string>? notes = null, string? cause = null)
        => new() { Outcome = outcome, Message = message, Details = details ?? Array.Empty<string>(), Notes = notes ?? Array.Empty<string>(), Cause = cause };
}

/// <summary>带一项数据的操作结果。</summary>
public sealed record OpResult<T> : OpResult
{
    public T? Value { get; init; }

    public static OpResult<T> With(Outcome outcome, string message, T? value, IReadOnlyList<string>? details = null, IReadOnlyList<string>? notes = null, string? cause = null)
        => new() { Outcome = outcome, Message = message, Value = value, Details = details ?? Array.Empty<string>(), Notes = notes ?? Array.Empty<string>(), Cause = cause };
}

/// <summary>过程消息的种类。</summary>
public enum OpEventKind
{
    /// <summary>一个写步骤的执行记录。</summary>
    Step,
    /// <summary>进行到哪了。</summary>
    Progress,
    /// <summary>操作流程中需要使用者知道的事。</summary>
    Notice,
    /// <summary>底层接口自己的提示, 例如读数库的状态变化; 不属于哪一次操作。</summary>
    Diagnostic,
}

/// <summary>后端在操作过程中发出的一条消息。写步骤带着它的执行记录。</summary>
public sealed record OpEvent(OpEventKind Kind, string Text, ActionStep? Record = null)
{
    /// <summary>写步骤的结局; 不是写步骤时为 null。</summary>
    public StepState? Step => Record?.State;
}

/// <summary>把一个写步骤的执行记录转成文字与结果。</summary>
internal static class StepResults
{
    /// <summary>生效时是系统返回的说明, 没生效时带上原因。</summary>
    public static string Text(ActionStep step)
        => step.Ok ? step.Detail ?? step.Title : $"{step.Title} 未生效 ← {step.Detail}";

    /// <summary>记进日志的一行: 步骤名, 后面跟系统返回的说明。</summary>
    public static string Line(ActionStep step)
        => step.Title + (string.IsNullOrEmpty(step.Detail) || step.Detail == step.Title ? string.Empty : $"  ← {step.Detail}");

    /// <summary>subject 是这一步针对的东西, 例如“充电上限 70%”; failure 是没有生效时怎么说, 例如“充电上限 70% 没有设置成功”。</summary>
    public static OpResult From(ActionStep step, string subject, string? failure = null)
        => step.State switch
        {
            StepState.Done => OpResult.Of(Outcome.Done, $"{subject}: {Text(step)}"),
            StepState.DryRun => OpResult.Of(Outcome.DryRun, $"演练: {step.Detail ?? step.Title}"),
            _ => OpResult.Of(Outcome.Failed, $"{failure ?? subject + "没有成功"}: {Text(step)}"),
        };
}
