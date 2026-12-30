using System.Globalization;

namespace RadioSignalUI.Services.TelemetryHub;

/// <summary>Decides when each webhook fires. Keeps what it needs between events: not thread-safe.</summary>
public sealed class WebhookTriggers
{
    private readonly Dictionary<string, DateTime> _lastFired = new();
    /// <summary>For the threshold triggers: past it already, so not armed until the number comes back.</summary>
    private readonly Dictionary<string, bool> _past = new();

    /// <summary>
    /// Takes a device's last logged reading at start, so that a threshold crossed before a restart doesn't fire again.
    /// </summary>
    public void Prime(DeviceEvent last)
    {
        foreach (var hook in last.Device.Webhooks)
            Crossed(hook, last);
    }

    /// <summary>The device's webhooks that a new event fires.</summary>
    /// <param name="previous">The event before it, or null for the first.</param>
    public IReadOnlyList<Webhook> OnEvent(DeviceEvent e, DeviceEvent? previous)
    {
        var fire = new List<Webhook>();
        foreach (var hook in e.Device.Webhooks)
        {
            // The threshold's state follows every event, even while the webhook is switched off
            bool crossed = Crossed(hook, e);
            bool due = hook.Trigger switch
            {
                WebhookTrigger.EveryEvent => true,
                WebhookTrigger.FieldChanged => previous?.Field(hook.Field) is { } before && e.Field(hook.Field) is { } now && before.Value != now.Value,
                WebhookTrigger.FieldEquals => e.Field(hook.Field) is { } field && Same(field, hook.Value),
                WebhookTrigger.CrossesAbove or WebhookTrigger.CrossesBelow => crossed,
                _ => false,
            };
            if (due && Allowed(hook, e.Utc))
                fire.Add(hook);
        }
        return fire;
    }

    public IReadOnlyList<Webhook> OnOverdue(WatchDevice device, bool overdue, DateTime utc) => device.Webhooks
        .Where(h => h.Trigger == (overdue ? WebhookTrigger.Overdue : WebhookTrigger.HeardAgain) && Allowed(h, utc))
        .ToArray();

    private bool Allowed(Webhook hook, DateTime utc)
    {
        if (!hook.Enabled)
            return false;
        if (_lastFired.TryGetValue(hook.Id, out var last) && utc - last < TimeSpan.FromSeconds(hook.MinIntervalSeconds))
            return false;
        _lastFired[hook.Id] = utc;
        return true;
    }

    private bool Crossed(Webhook hook, DeviceEvent e)
    {
        if (hook.Trigger is not (WebhookTrigger.CrossesAbove or WebhookTrigger.CrossesBelow) || e.Field(hook.Field)?.Number is not double number)
            return false;
        double sign = hook.Trigger == WebhookTrigger.CrossesAbove ? 1 : -1;
        double beyond = (number - hook.Threshold) * sign;
        string key = $"{hook.Id}|{hook.Trigger}|{hook.Field}|{hook.Threshold.ToString(CultureInfo.InvariantCulture)}";
        if (!_past.TryGetValue(key, out bool past))
        {
            // The first reading only says which side it is on
            _past[key] = beyond > 0;
            return false;
        }
        if (past)
        {
            if (beyond <= -Math.Max(0, hook.Margin))
                _past[key] = false;
            return false;
        }
        if (beyond <= 0)
            return false;
        _past[key] = true;
        return true;
    }

    private static bool Same(FieldReading field, string wanted) =>
        string.Equals(field.Value, wanted.Trim(), StringComparison.OrdinalIgnoreCase)
        || (field.Number is double n && double.TryParse(wanted, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) && Math.Abs(n - w) < 1e-9);
}
