using MFAAvalonia.Services;
using Newtonsoft.Json;

namespace MFAAvalonia.Helper.ValueType;

public partial class DragItemViewModel
{
    private TaskRunFeedback? _feedback;
    [JsonIgnore]
    public TaskRunFeedback? Feedback
    {
        get => _feedback;
        internal set => SetProperty(ref _feedback, value);
    }

    partial void OnCompletedRunCountChanged(int value)
    {
        if (Feedback is { PlaybackOnly: true } report) Feedback = report with { Confirmed = value };
    }

    partial void OnRunStateChanged(TaskRunState value)
    {
        if (value == TaskRunState.Failed || value == TaskRunState.Stopped && Feedback?.Cause == "unbound_script")
            Feedback = (Feedback ?? new TaskRunFeedback(RunId)).OnFailure(this);
        else if (value != TaskRunState.Running)
            Feedback = null;
    }
}
