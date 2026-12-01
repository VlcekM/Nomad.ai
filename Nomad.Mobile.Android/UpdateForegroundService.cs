using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Nomad.Mobile.Android;

/// <summary>
/// Short-lived foreground service kept running only while Nomad downloads and hands off a self-update, so Android does not
/// freeze the network socket or put the CPU to sleep if the user locks the screen or switches apps.
/// </summary>
[Service(Name = "ai.nomad.mobile.UpdateForegroundService", Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class UpdateForegroundService : Service
{
    private const string ChannelId = "nomad_update";
    private const int NotificationId = 1001;
    private const string ExtraMessage = "message";
    private const long MaxWakeLockMs = 15L * 60 * 1000;

    private static volatile bool _wantRunning;
    private static volatile bool _isRunning;

    private PowerManager.WakeLock? _wakeLock;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var message = intent?.GetStringExtra(ExtraMessage) ?? "Downloading Nomad update…";
        EnsureChannel(this);
        var notification = BuildNotification(this, message);
        // Always enter foreground before stopping, or Android 9+ throws if StopService races StartForegroundService.
        StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
        _isRunning = true;
        if (!_wantRunning)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        AcquireWakeLock();
        return StartCommandResult.NotSticky;
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        _wantRunning = false;
        ReleaseWakeLock();
        StopSelf();
    }

    public override void OnDestroy()
    {
        _isRunning = false;
        ReleaseWakeLock();
        CancelNotification(this);
        base.OnDestroy();
    }

    internal static void Start(Context context, string message)
    {
        _wantRunning = true;
        try
        {
            var intent = new Intent(context, typeof(UpdateForegroundService));
            intent.PutExtra(ExtraMessage, message);
            context.StartForegroundService(intent);
        }
        catch (Exception)
        {
            _wantRunning = false;
            // Best effort: Android 12+ can refuse a foreground service start if already backgrounded.
        }
    }

    internal static void UpdateNotification(Context context, string message)
    {
        if (!_isRunning || !_wantRunning)
        {
            return;
        }

        try
        {
            EnsureChannel(context);
            if (context.GetSystemService(NotificationService) is NotificationManager manager)
            {
                manager.Notify(NotificationId, BuildNotification(context, message));
            }
        }
        catch (Exception)
        {
        }
    }

    internal static void Stop(Context context)
    {
        _wantRunning = false;
        if (!_isRunning)
        {
            // OnStartCommand will enter foreground and immediately StopSelf() when it arrives.
            return;
        }

        try
        {
            context.StopService(new Intent(context, typeof(UpdateForegroundService)));
        }
        catch (Exception)
        {
        }
    }

    private static void CancelNotification(Context context)
    {
        try
        {
            if (context.GetSystemService(NotificationService) is NotificationManager manager)
            {
                manager.Cancel(NotificationId);
            }
        }
        catch (Exception)
        {
        }
    }

    private void AcquireWakeLock()
    {
        try
        {
            if (_wakeLock is null && GetSystemService(PowerService) is PowerManager power)
            {
                _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "Nomad:AppUpdate");
                _wakeLock?.SetReferenceCounted(false);
            }

            if (_wakeLock is { IsHeld: false })
            {
                _wakeLock.Acquire(MaxWakeLockMs);
            }
        }
        catch (Exception)
        {
        }
    }

    private void ReleaseWakeLock()
    {
        try
        {
            if (_wakeLock is { IsHeld: true })
            {
                _wakeLock.Release();
            }
        }
        catch (Exception)
        {
        }
    }

    private static void EnsureChannel(Context context)
    {
        if (context.GetSystemService(NotificationService) is NotificationManager manager
            && manager.GetNotificationChannel(ChannelId) is null)
        {
            var channel = new NotificationChannel(ChannelId, "App updates", NotificationImportance.Low)
            {
                Description = "Progress while Nomad downloads an update.",
            };
            manager.CreateNotificationChannel(channel);
        }
    }

    private static Notification BuildNotification(Context context, string message)
    {
        var open = new Intent(context, typeof(MainActivity));
        open.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pending = PendingIntent.GetActivity(context, 0, open, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        return new Notification.Builder(context, ChannelId)
            .SetContentTitle("Nomad")
            .SetContentText(message)
            .SetSmallIcon(context.ApplicationInfo?.Icon ?? global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetContentIntent(pending)
            .Build();
    }
}
