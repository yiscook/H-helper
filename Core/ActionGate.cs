namespace HHelper.Core;

public enum StepState
{
    Done,
    DryRun,
    Failed,
}

/// <summary>一个写操作步骤的执行记录。</summary>
public sealed record ActionStep(string Title, string? Detail, StepState State)
{
    public bool Ok => State != StepState.Failed;

    public string StateText => State switch
    {
        StepState.Done => "已执行",
        StepState.DryRun => "演练",
        _ => "失败",
    };
}

/// <summary>
/// 所有会改变系统状态的写操作的统一入口。演练模式下只记录意图不执行,
/// 用于在不触碰真实硬件的前提下走通整条操作流程。
/// </summary>
public static class ActionGate
{
    private static int _dryRun = 1;

    public static event Action<ActionStep>? StepRaised;

    /// <summary>为 true 时写操作只记录不执行。启动时由命令行参数 --dry 决定。</summary>
    public static bool DryRun
    {
        get => Volatile.Read(ref _dryRun) != 0;
        set => Volatile.Write(ref _dryRun, value ? 1 : 0);
    }

    /// <summary>执行一个同步写操作; 演练模式下用 dryRunDetail 描述本应执行的内容。</summary>
    public static ActionStep Run(string title, string dryRunDetail, Func<string?> action)
    {
        ActionStep step;
        if (DryRun)
        {
            step = new ActionStep(title, dryRunDetail, StepState.DryRun);
        }
        else
        {
            try
            {
                step = new ActionStep(title, action(), StepState.Done);
            }
            catch (Exception e)
            {
                step = new ActionStep(title, e.Message, StepState.Failed);
            }
        }
        StepRaised?.Invoke(step);
        return step;
    }

    /// <summary>执行一个异步写操作; 演练模式下用 dryRunDetail 描述本应执行的内容。</summary>
    public static async Task<ActionStep> RunAsync(string title, string dryRunDetail, Func<Task<string?>> action)
    {
        ActionStep step;
        if (DryRun)
        {
            step = new ActionStep(title, dryRunDetail, StepState.DryRun);
        }
        else
        {
            try
            {
                step = new ActionStep(title, await action().ConfigureAwait(false), StepState.Done);
            }
            catch (Exception e)
            {
                step = new ActionStep(title, e.Message, StepState.Failed);
            }
        }
        StepRaised?.Invoke(step);
        return step;
    }
}
