using UnityEngine;

public class PlaySoundOnYPass : MonoBehaviour
{
    public AudioSource audioSource, vibrationSource;
    public AudioClip soundClip, vibrationClip;
    public float[] yThresholds;       // ideally sorted ascending
    public GameObject trackingObject;

    private float lastY;
    // Optional: small cooldown to avoid rapid spam if vibrating near a level
    public float minInterval = 0.05f;
    private float lastPlayTime;

    void Start()
    {
        if (audioSource == null) audioSource = GetComponent<AudioSource>();
        if (!audioSource || !soundClip || !trackingObject)
        {
            Debug.LogError("Assign AudioSource, soundClip and trackingObject.");
            enabled = false;
            return;
        }
        lastY = trackingObject.transform.position.y;
    }

    void Update()
    {
        float y = trackingObject.transform.position.y;

        for (int i = 0; i < yThresholds.Length; i++)
        {
            float t = yThresholds[i];

            // crossed either direction if signs differ (and not exactly equal)
            float prev = lastY - t;
            float curr = y - t;

            if (Mathf.Sign(prev) != Mathf.Sign(curr) && prev != 0f && curr != 0f)
            {
                if (Time.time - lastPlayTime >= minInterval)
                {
                    audioSource.PlayOneShot(soundClip);
                    vibrationSource.PlayOneShot(vibrationClip);
                    lastPlayTime = Time.time;
                    // Debug.Log($"Crossed Y = {t}, sound played!");
                }
            }
        }

        lastY = y;
    }
}
