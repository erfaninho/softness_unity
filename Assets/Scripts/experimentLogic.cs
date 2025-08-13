using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

public class StiffnessExperiment : MonoBehaviour
{
    [System.Serializable]
    public class Trial
    {
        public int condition;
        public int stiffness;
    }

    public ArticulationBody targetBody;
    public GameObject pressure;
    public GameObject[] selectableObjects;
    public Material startMaterial, doneMaterial, overDoneMaterial;

    public GameObject ratingUI;
    public Button[] ratingButtons;

    private List<Trial> sequence = new List<Trial>();
    private int currentTrialIndex = 0;
    private int pressCount = 0;
    private bool waitingForRating = false;
    private bool[] hasReachedOverDone;
    private bool released = false, started = false;

    void Start()
    {
        // Build shuffled sequence of condition-stiffness pairs
        int[] conditions = { 0, 1, 2, 3, 4, 5, 6 };
        int[] stiffnesses = { 0, 1, 2 };

        for (int i = 0; i < 10; i++) // Repeat block 10 times (or adjust as needed)
        {
            ShuffleArray(conditions);
            foreach (int condition in conditions)
            {
                ShuffleArray(stiffnesses);
                foreach (int stiffness in stiffnesses)
                {
                    Trial trial = new Trial { condition = condition, stiffness = stiffness };
                    sequence.Add(trial);
                }
            }
        }

        hasReachedOverDone = new bool[selectableObjects.Length];
        foreach (GameObject obj in selectableObjects)
        {
            obj.GetComponent<Renderer>().material = startMaterial;
        }

        SetupRatingButtons();
        StartCoroutine(ExperimentRoutine());
    }

    void Update()
    {
        if (waitingForRating || currentTrialIndex >= sequence.Count) return;

        Rigidbody rb = pressure.GetComponent<Rigidbody>();
        float mass = rb.mass;

        int visualIndex = sequence[currentTrialIndex].condition;
        GameObject obj = selectableObjects[visualIndex];
        Renderer renderer = obj.GetComponent<Renderer>();

        if (mass < 2)
        {
            if (!released && started)
            {
                released = true;
                started = false;
                pressCount++;
            }
        }
        else
        {
            started = true;
        }

        if (mass >= 50 && !hasReachedOverDone[visualIndex])
        {
            renderer.material = overDoneMaterial;
            hasReachedOverDone[visualIndex] = true;
        }
        else if (mass >= 30 && !hasReachedOverDone[visualIndex])
        {
            renderer.material = doneMaterial;
        }
    }

    IEnumerator ExperimentRoutine()
    {
        while (currentTrialIndex < sequence.Count)
        {
            pressCount = 0;
            Trial current = sequence[currentTrialIndex];

            ApplyStiffness(current.stiffness);

            Debug.Log($"Trial {currentTrialIndex + 1}: Condition {current.condition}, Stiffness {current.stiffness}");

            // Wait for 2 complete presses
            yield return new WaitUntil(() => pressCount >= 2);

            // Ask for rating
            waitingForRating = true;
            ratingUI.SetActive(true);
            Debug.Log("Waiting for stiffness rating...");

            // Wait until user rates
            yield return new WaitUntil(() => !waitingForRating);

            currentTrialIndex++;
        }

        Debug.Log("All trials complete.");
    }

    void ApplyStiffness(int stiffnessIndex)
    {
        float newStiffness = 0f;

        switch (stiffnessIndex)
        {
            case 0:
                newStiffness = 2500f;
                break;
            case 1:
                newStiffness = 5000f;
                break;
            case 2:
                newStiffness = 7500f;
                break;
            default:
                Debug.LogWarning("Invalid stiffness index: " + stiffnessIndex);
                return;
        }

        ArticulationDrive drive = targetBody.xDrive;
        drive.stiffness = newStiffness;
        targetBody.xDrive = drive;

        Debug.Log("Stiffness set to: " + newStiffness);
    }

    void ShuffleArray(int[] array)
    {
        for (int i = 0; i < array.Length; i++)
        {
            int rand = Random.Range(i, array.Length);
            int temp = array[i];
            array[i] = array[rand];
            array[rand] = temp;
        }
    }

    void SetupRatingButtons()
    {
        foreach (Button btn in ratingButtons)
        {
            btn.onClick.AddListener(() =>
            {
                int rating = int.Parse(btn.name); // Button name should be "1" to "10"
                Debug.Log("User rated: " + rating);
                ratingUI.SetActive(false);
                waitingForRating = false;

                // Optionally: store rating with sequence[currentTrialIndex]
            });
        }

        ratingUI.SetActive(false);
    }
}
