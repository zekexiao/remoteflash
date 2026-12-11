using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using RemoteFlash.App;
using RemoteFlash.App.Services;
// The alias must not be "App": inside namespace RemoteFlash.Android the simple
// name App already resolves to the RemoteFlash.App namespace.
using RfApp = RemoteFlash.App.App;

namespace RemoteFlash.Android;

// Avalonia 12 moved app initialization from the activity to an Application
// subclass. The video host factory must be registered before the first
// activity creates its view tree.
[Application]
public class RemoteFlashApplication : AvaloniaAndroidApplication<RfApp>
{
    protected RemoteFlashApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // The shared view model is constructed while this Application starts
        // (SetupWithLifetime -> OnFrameworkInitializationCompleted), before any
        // activity exists, and it decrypts control.json right there. The
        // Keystore protector therefore has to be in place here; installing it
        // in an activity would leave every stored secret unreadable and get
        // the ciphertext overwritten with empty strings on the next save.
        SecretStore.Current = new AndroidSecretStore();
        VideoHostFactory.Create = session => new AndroidVideoHost(session);
        SessionViewFactory.Create = session => new RemoteFlash.App.Views.SessionView { DataContext = session };
        return base.CustomizeAppBuilder(builder);
    }
}
