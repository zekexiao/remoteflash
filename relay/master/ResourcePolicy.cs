
namespace Remoteflash.Master;

public sealed partial class ResourceService
{
    // Loaded from rf_resource_deliveries at startup and updated after SaveDelivery.
    // The signer holds the account gate; do not enter Store under this lock.
    internal long DeliveredPolicySerial(string deviceId)
    {
        lock (_deliveries)
            return _deliveries.TryGetValue(deviceId, out var delivery) ? delivery.Revision : 0;
    }
}

public sealed partial class AccountService
{
    // A plan-local revision can decrease on reassignment, and overrides do not
    // change it. Give each distinct effective snapshot a per-device serial.
    private readonly Dictionary<string, (string Snapshot, long Serial, long Renewed)> _policySerials = new();

    public byte[] MakeResourcePolicy(string deviceId)
    {
        lock (_gate)
        {
            if (!_data.Devices.TryGetValue(deviceId, out var device) || device.HostKey.Length != Wire.IdentityKeySize ||
                deviceId.Length != Wire.IdSize || !_data.Users.TryGetValue(device.UserId, out var owner) || owner.Status != "active")
                return [];
            long now = Now();
            var plan = Plans.Resolve(device.UserId, deviceId);
            long expiry = Math.Min(now + 45, plan["nextChangeAt"]?.Deserialize<long>() ?? long.MaxValue);
            if (expiry <= now) return [];
            var limits = plan["limits"]!.AsObject();
            string snapshot = plan.ToJsonString();
            long delivered = Resources.DeliveredPolicySerial(deviceId);
            if (!_policySerials.TryGetValue(deviceId, out var last) || last.Serial < delivered ||
                last.Snapshot != snapshot || now < last.Renewed || now - last.Renewed >= 20)
            {
                long floor = Math.Max(delivered, last.Serial);
                if (floor == long.MaxValue) return []; // Never wrap or reuse a serial for new limits.
                last = (snapshot, Math.Max(DateTime.UtcNow.Ticks, floor + 1), now);
                _policySerials[deviceId] = last;
            }
            // RFP1, little endian. See resource_policy.h for the signed layout.
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write("RFP1"u8);
            writer.Write(Encoding.ASCII.GetBytes(deviceId));
            writer.Write(device.HostKey);
            writer.Write(last.Serial);
            writer.Write(now);
            writer.Write(expiry);
            string[] flags = ["accept", "input", "keyboard", "mouse", "ime", "clipboardRead", "clipboardWrite",
                "upload", "download", "browse", "delete", "rename", "createDirectory", "audio", "hevc", "h264",
                "chroma444", "chroma420", "originalResolution", "customQuality", "customFps", "lanEnabled",
                "p2pEnabled", "relayEnabled", "lanAudio", "p2pAudio", "relayAudio", "av1", "vp9"];
            // New codec permissions default to whether any legacy codec is
            // allowed, so a plan that explicitly forbids both H.264 and HEVC
            // cannot silently grant AV1/VP9 by omitting the new keys. Hosts
            // receiving old signed policies (bits absent) deny both as well.
            bool legacyCodecAllowed = (limits["h264"]?.GetValue<bool>() ?? true) ||
                                      (limits["hevc"]?.GetValue<bool>() ?? true);
            uint permissions = 0;
            for (int i = 0; i < flags.Length; i++)
            {
                bool allowed = limits[flags[i]]?.GetValue<bool>() ??
                               (flags[i] is "av1" or "vp9" ? legacyCodecAllowed : true);
                if (allowed) permissions |= 1u << i;
            }
            writer.Write(permissions);
            foreach (string path in new[] { "lan", "p2p", "relay" })
                foreach (string field in new[] { "VideoKbps", "Fps", "Width", "Height", "FileKbps" })
                    writer.Write(checked((uint)(limits[path + field]?.Deserialize<long>() ?? uint.MaxValue)));
            foreach (string key in new[] { "maxIncoming", "maxPerDevice", "maxRelaySessions", "maxDurationSeconds",
                "idleTimeoutSeconds", "sessionKbps", "maxFileBytes", "maxBatchBytes", "uploadKbps", "downloadKbps",
                "dailyFileBytes", "monthlyFileBytes" })
                writer.Write(limits[key]?.Deserialize<ulong>() ?? ulong.MaxValue);
            writer.Write(Sign(stream.ToArray()));
            return stream.ToArray();
        }
    }
}
