using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;

namespace RemoteFlash.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private int _planGeneration;
    private int _accountQuery;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AccountPlanLabel), nameof(CanControlOthers), nameof(ControlPolicyText))]
    private PlanDetails? _accountDetails;
    [ObservableProperty] private PlanDetails? _deviceDetails;
    [ObservableProperty] private string _accountPlanError = "";
    [ObservableProperty] private string _devicePlanError = "";

    partial void OnAccountDetailsChanged(PlanDetails? value) => Main.DeviceList.NotifyControlPolicyChanged();

    partial void OnAccountSignedInChanged(bool value)
    {
        ++_accountQuery;
        AccountDetails = null;
        AccountPlanError = "";
    }

    private void ResetPlans()
    {
        ++_planGeneration;
        ++_accountQuery;
        AccountDetails = DeviceDetails = null;
        AccountPlanError = DevicePlanError = "";
    }

    [RelayCommand]
    private async Task RefreshPlansAsync()
    {
        if (!IsEnterprise) return;
        if (DeploymentId.Length == 0)
        {
            await RefreshCapabilitiesAsync();
            if (DeploymentId.Length == 0) AccountPlanError = EnterpriseCheckError.Length > 0 ? EnterpriseCheckError : Strings.EnterpriseSetupRequired;
            return;
        }
        DevicePlanError = "";
        await Task.WhenAll(RefreshEntitlementsAsync(), RefreshDevicePolicyAsync());
    }

    private async Task RefreshEntitlementsAsync()
    {
        if (!AccountSignedIn || Main.Settings.AccountDeploymentId != DeploymentId) return;
        var query = ++_accountQuery;
        var origin = AccountServer;
        var token = _accountToken;
        var deployment = DeploymentId;
        bool Current() => query == _accountQuery && AccountSignedIn && token == _accountToken &&
            origin == AccountServer && deployment == DeploymentId;
        try
        {
            var response = await _account.EntitlementsAsync(origin, token);
            if (!Current()) return;
            response.TryGetProperty("resourcePolicy", out var policy);
            response.TryGetProperty("usage", out var usage);
            var details = PlanDetails.Read(policy, usage) ?? throw new AccountException(Strings.AccountServerInvalidResponse);
            AccountPlanError = "";
            AccountDetails = details;
            if (!details.Control) await EndOutboundSessionsAsync(Strings.ControlPolicyControlledOnly);
        }
        catch (AccountException error)
        {
            if (!Current()) return;
            AccountPlanError = error.Message;
            if (error.IsAuthorizationFailure) await HandleAccountAuthFailureAsync(error);
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException)
        {
            if (Current()) AccountPlanError = Strings.AccountServerInvalidResponse;
        }
    }
}
