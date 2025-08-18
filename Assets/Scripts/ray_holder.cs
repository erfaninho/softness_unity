using UnityEngine;
using System.Collections;

public class RightHandRayLogger : MonoBehaviour
{
    public Transform rightHandAnchor;
    public LayerMask hitMask = ~0;
    public float rayLength = 8f;

    public float barLeftX = -11f; // maps to value 0
    public float barRightX = -4f; // maps to value 10

    private LineRenderer lr;

    void Start()
    {
        lr = gameObject.AddComponent<LineRenderer>();
        lr.positionCount = 2;
        lr.startWidth = 0.01f;
        lr.endWidth = 0.002f;
        lr.material = new Material(Shader.Find("Unlit/Color"));
        lr.material.color = Color.cyan;
    }

    public IEnumerator WaitForRayNumber(System.Action<float> onPicked)
    {
        bool picked = false;
        float number = 0f;

        while (!picked)
        {
            Vector3 start = rightHandAnchor.position;
            Vector3 dir = rightHandAnchor.forward;
            lr.SetPosition(0, start);

            if (Physics.Raycast(start, dir, out RaycastHit hit, rayLength, hitMask))
            {
                lr.SetPosition(1, hit.point);

                if (OVRInput.GetDown(OVRInput.Button.PrimaryIndexTrigger, OVRInput.Controller.RTouch))
                {
                    float t = Mathf.InverseLerp(barLeftX, barRightX, hit.point.x);
                    float mappedValue = Mathf.Lerp(0f, 10f, t);
                    number = mappedValue;
                    Debug.LogError($"Picked number: {number} at {hit.point}");
                    picked = true;
                }
            }
            else
            {
                lr.SetPosition(1, start + dir * rayLength);
            }

            yield return null;
        }

        onPicked?.Invoke(number);
    }
}
