using System;

namespace RadioSignalUI.Services;

public class ToastService
{
    public event Action<string, int>? OnShow;
    public event Action? OnDismiss;

    public void Show(string message, int durationMs = 4000)
    {
        OnShow?.Invoke(message, durationMs);
    }

    public void Dismiss()
    {
        OnDismiss?.Invoke();
    }
}
