using System;
using System.Threading.Tasks;

namespace RadioSignalUI.Services;

/// <summary>A button shown in a toast, such as Undo. Clicking it dismisses the toast.</summary>
public sealed record ToastAction(string Label, Func<Task> Callback);

public class ToastService
{
    public event Action<string, int, ToastAction?>? OnShow;
    public event Action? OnDismiss;

    public void Show(string message, int durationMs = 4000)
    {
        OnShow?.Invoke(message, durationMs, null);
    }

    public void Show(string message, ToastAction action, int durationMs = 8000)
    {
        OnShow?.Invoke(message, durationMs, action);
    }

    public void Dismiss()
    {
        OnDismiss?.Invoke();
    }
}
