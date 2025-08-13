using System.Net.Sockets;
using System.Text;
using System.Globalization;
using System.Threading.Tasks;
using UnityEngine;

public class UdpSenselReceiver : MonoBehaviour
{
    [Header("UDP")]
    public int listenPort = 8899;     // must match your Python sender
    UdpClient udp;

    [Header("Target")]
    public Rigidbody targetRigidbody; // assign in Inspector

    [Header("Mapping")]
    public float inputMin = 0f;       // total_force min
    public float inputMax = 2000f;    // total_force max (from your spec)
    public float massMin = 0f;        // output mass min
    public float massMax = 300f;      // output mass max

    // Thread-safe handoff to main thread
    float latestMass;
    volatile bool hasNewValue;

    void Start()
    {
        udp = new UdpClient(listenPort);
        udp.EnableBroadcast = true; // harmless for localhost
        _ = ReceiveLoop();          // fire-and-forget background loop
    }

    async Task ReceiveLoop()
    {
        while (true)
        {
            UdpReceiveResult res;
            try
            {
                res = await udp.ReceiveAsync();
            }
            catch (System.ObjectDisposedException)
            {
                break; // socket closed in OnDestroy
            }
            catch (System.Exception ex)
            {
                Debug.LogException(ex);
                continue;
            }

            if (TryParseTotalForce(res.Buffer, out float totalForce))
            {
                // Clamp to expected range then map 0..1500 -> 0..150
                float clamped = Mathf.Clamp(totalForce, inputMin, inputMax);
                float t = (clamped - inputMin) / Mathf.Max(0.0001f, inputMax - inputMin);
                float mappedMass = Mathf.Lerp(massMin, massMax, t);

                latestMass = mappedMass;
                hasNewValue = true;
            }
        }
    }

    // Expects "movement,x,y,total_force" or just "total_force"
    static bool TryParseTotalForce(byte[] data, out float totalForce)
    {
        string s = Encoding.UTF8.GetString(data).Trim();
        // Normalize decimal separator just in case
        s = s.Replace(',', ','); // CSV commas remain; below we parse with InvariantCulture

        // First try CSV with 4+ fields
        string[] parts = s.Split(',');
        if (parts.Length >= 4 &&
            float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out totalForce))
        {
            return true;
        }

        // Fallback: single number packet
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out totalForce))
            return true;

        totalForce = 0f;
        return false;
    }

    void Update()
    {
        if (hasNewValue && targetRigidbody != null)
        {
            targetRigidbody.mass = latestMass;
            hasNewValue = false;
        }
    }

    void OnDestroy()
    {
        udp?.Close();
        udp = null;
    }
}
