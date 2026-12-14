using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace HomeCare.Procedures.Actions
{
    /// <summary>The one patient this headset is paired with. Token is this headset's own credential.</summary>
    public sealed class PairedPatient
    {
        public string PatientId, Name, ProcedureTitle, NurseName, Token;
    }

    /// <summary>
    /// Pairs the headset with a patient: the headset shows a 6-digit code, the nurse types it on the phone.
    /// The pairing is kept in PlayerPrefs (private app storage). See CarePlanServer/accounts.py.
    /// </summary>
    public sealed class HeadsetPairing
    {
        const string Key = "AHC.HeadsetPairing";

        public string Code { get; private set; }
        public DateTime ExpiresAt { get; private set; }
        string _secret;

        public static PairedPatient Load()
        {
            try
            {
                var paired = JsonConvert.DeserializeObject<PairedPatient>(PlayerPrefs.GetString(Key, ""));
                return string.IsNullOrEmpty(paired?.PatientId) || string.IsNullOrEmpty(paired.Token) ? null : paired;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>Replaces the pairing. An earlier patient's saved plan is removed from the headset.</summary>
        public static void Save(PairedPatient paired)
        {
            var old = Load();
            if (old != null && old.PatientId != paired.PatientId) CarePlanCloud.DeleteCached(old.PatientId);
            PlayerPrefs.SetString(Key, JsonConvert.SerializeObject(paired));
            PlayerPrefs.Save();
        }

        /// <summary>Forgets the pairing and the patient's saved plan.</summary>
        public static void Clear()
        {
            var old = Load();
            if (old != null) CarePlanCloud.DeleteCached(old.PatientId);
            PlayerPrefs.DeleteKey(Key);
            PlayerPrefs.Save();
        }

        /// <summary>Asks the server for a code. The current pairing, if any, stays valid until a nurse enters the new code.</summary>
        public async Task StartAsync(string baseUrl, CancellationToken cancellation)
        {
            string name = string.IsNullOrEmpty(SystemInfo.deviceModel) ? "Headset" : SystemInfo.deviceModel;
            var reply = JObject.Parse(await CarePlanCloud.SendAsync("POST", baseUrl, "/api/pairing/headset", Load()?.Token,
                new JObject { ["device_name"] = name.Length > 60 ? name.Substring(0, 60) : name }.ToString(Formatting.None), cancellation));
            Code = (string)reply["code"];
            _secret = (string)reply["secret"];
            ExpiresAt = DateTime.UtcNow.AddSeconds((int?)reply["expires_in"] ?? 0);
            if (string.IsNullOrEmpty(Code) || string.IsNullOrEmpty(_secret)) throw new InvalidOperationException("The server sent no pairing code.");
        }

        /// <summary>"waiting", "expired", or "paired" (then the pairing has been saved).</summary>
        public async Task<string> PollAsync(string baseUrl, CancellationToken cancellation)
        {
            string secret = _secret;
            var reply = JObject.Parse(await CarePlanCloud.SendAsync("GET", baseUrl, "/api/pairing/headset", secret, null, cancellation));
            string status = (string)reply["status"];
            if (status != "paired" || secret != _secret) return secret == _secret ? status : "waiting";
            var patient = reply["patient"];
            Save(new PairedPatient
            {
                PatientId = (string)patient["id"], Name = (string)patient["name"], ProcedureTitle = (string)patient["procedure_title"],
                NurseName = (string)patient["nurse_name"], Token = secret,
            });
            return status;
        }
    }
}
