using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Oculus.Interaction.Surfaces;
using UnityEngine;
using UnityGLTF.Interactivity.Schema;
// using UnityEngine.SceneManagement;
public class SelectableObjectManager : MonoBehaviour
{
    public RightHandRayLogger rayLogger;
    public GameObject[] selectableObjects;
    public ArticulationBody[] bridgePlanes;
    public Material startMaterial;
    public Material doneMaterial;
    public Material overDoneMaterial;
    public bool[] hasReachedOverDone;
    private bool released, started;
    public GameObject pressure, startScene, visualSetup, contactPoint, ratingCylinder;
    public AudioSource soundSetup, vibrationSetup;
    public int testPhase = 0;
    private MeshRenderer[] visualSetupMesh;

    private List<float> userChoice = new List<float>();
    private List<int> sequence = new List<int>();
    private List<int> shortTest = new List<int> { 0, 1, 2, 2, 1 };
    private int[] conditions = { 0, 1, 2, 3, 4, 5, 6 };
    public string participant_id;

    int sequenceCounter = 0, conditionCounter = 0;

    public bool testDone, userPicked, testStart;

    float pickedNumber;

    [Serializable]
    public class SessionData
    {
        public List<float> userChoice;
        public List<int> sequence;
        public int[] conditions;

        public string build;
        internal string participant_id;
    }

    void Start()
    {
        for (int i = 0; i < 2; i++)
        {
            hasReachedOverDone = new bool[selectableObjects.Length];
            GameObject obj = selectableObjects[i];
            Renderer renderer = obj.GetComponent<Renderer>();
            renderer.material = startMaterial;
        }

        int[] stiffnesses = { 0, 1, 2 };

        ShuffleArray(conditions);
        Debug.Log(string.Join(" ", conditions));

        for (int i = 0; i < 70; i++)
        {
            ShuffleArray(stiffnesses);
            foreach (int stiffness in stiffnesses)
            {
                sequence.Add(stiffness);
            }
        }
        Debug.Log(string.Join(", ", sequence));

        soundSetup.gameObject.SetActive(true);
        vibrationSetup.gameObject.SetActive(true);
        visualSetup.SetActive(true);

        StartCoroutine(QuickTest());
    }

    void Update()
    {

    }



    void ShuffleArray(int[] array)
    {
        for (int i = 0; i < array.Length; i++)
        {
            int randomIndex = UnityEngine.Random.Range(i, array.Length);
            int temp = array[i];
            array[i] = array[randomIndex];
            array[randomIndex] = temp;
        }
    }

    IEnumerator QuickTest()
    {
        startScene.SetActive(true);
        while (!Input.GetKeyDown(KeyCode.Return))
        {
            yield return null;
        }
        startScene.SetActive(false);
        while (sequenceCounter < 5)
        {
            ratingCylinder.SetActive(false);
            visualSetup.SetActive(true);
            Debug.Log("ًQuick Test number: " + (sequenceCounter + 1));
            int completedTries = 0;
            userPicked = false;
            testDone = false;
            for (int i = 0; i < 2; i++)
            {
                hasReachedOverDone[i] = false;
                GameObject obj = selectableObjects[i];
                Renderer renderer = obj.GetComponent<Renderer>();
                renderer.material = startMaterial;
            }

            visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
            foreach (MeshRenderer mesh in visualSetupMesh)
            {
                mesh.enabled = true;
            }

            foreach (ArticulationBody plane in bridgePlanes)
            {
                ArticulationDrive drive = plane.xDrive;
                // Debug.Log(drive.stiffness + " " + sequence[sequenceCounter]);
                switch (shortTest[sequenceCounter])
                {
                    case 0:
                        soundSetup.volume = 0.25f;
                        vibrationSetup.volume = 0.25f;
                        drive.stiffness = 1000;
                        drive.damping = 100;
                        // Debug.Log("stifness is " + 2500);
                        break;

                    case 1:
                        soundSetup.volume = 0.50f;
                        vibrationSetup.volume = 0.50f;
                        drive.stiffness = 1500;
                        drive.damping = 150;
                        // Debug.Log("stifness is " + 5000);
                        break;

                    case 2:
                        soundSetup.volume = 0.75f;
                        vibrationSetup.volume = 0.75f;
                        drive.stiffness = 2500;
                        drive.damping = 250;
                        // Debug.Log("stifness is " + 7500);
                        break;

                    default:
                        break;
                }
                plane.xDrive = drive;
                // Debug.Log(plane.xDrive.stiffness);
            }

            while (!testDone)
            {
                Rigidbody rigidbody = pressure.GetComponent<Rigidbody>();
                float mass = rigidbody.mass;

                GameObject obj = selectableObjects[testPhase];
                Renderer renderer = obj.GetComponent<Renderer>();

                if (mass < 2)
                {
                    if (!released && started)
                    {
                        released = true;
                        started = false;

                        completedTries++;

                        if (testPhase == 0)
                        {
                            testPhase++;
                        }
                        else
                        {
                            testPhase = 0;
                        }
                    }
                }
                else
                {
                    started = true;
                    released = false;
                }

                if (mass >= 50 && !hasReachedOverDone[testPhase])
                {
                    renderer.material = overDoneMaterial;
                    hasReachedOverDone[testPhase] = true;
                }
                else if (mass >= 30 && !hasReachedOverDone[testPhase])
                {
                    renderer.material = doneMaterial;
                }

                if (completedTries >= 2)
                {
                    Debug.LogError("Waiting for user to press a number (0–9)...");
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = false;
                    }
                    ratingCylinder.SetActive(true);
                    yield return StartCoroutine(rayLogger.WaitForRayNumber(num => pickedNumber = num));
                    Debug.LogError("User picked number: " + pickedNumber);
                    sequenceCounter++;
                    testDone = true;
                    userChoice.Add(pickedNumber);
                }

                yield return null;
            }
        }
        Debug.Log(string.Join(", ", userChoice));
        sequenceCounter = 0;
        StartCoroutine(Experiment());
    }

    IEnumerator Experiment()
    {
        startScene.SetActive(true);
        while (!Input.GetKeyDown(KeyCode.Return))
        {
            yield return null;
        }
        startScene.SetActive(false);

        while (sequenceCounter < sequence.Count)
        {
            Debug.Log("Test number: " + (sequenceCounter + 1));
            int completedTries = 0;
            userPicked = false;
            testDone = false;
            for (int i = 0; i < 2; i++)
            {
                hasReachedOverDone[i] = false;
                GameObject obj = selectableObjects[i];
                Renderer renderer = obj.GetComponent<Renderer>();
                renderer.material = startMaterial;
            }

            conditionCounter = sequenceCounter / 30;

            switch (conditions[conditionCounter])
            {
                case 0:
                    soundSetup.volume = 0;
                    vibrationSetup.volume = 1;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = false;
                    }
                    break;

                case 1:
                    soundSetup.volume = 1;
                    vibrationSetup.volume = 0;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = false;
                    }
                    break;

                case 2:
                    soundSetup.volume = 0;
                    vibrationSetup.volume = 0;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = true;
                    }
                    break;

                case 3:
                    soundSetup.volume = 1;
                    vibrationSetup.volume = 1;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = false;
                    }
                    break;

                case 4:
                    soundSetup.volume = 0;
                    vibrationSetup.volume = 1;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = true;
                    }
                    break;

                case 5:
                    soundSetup.volume = 1;
                    vibrationSetup.volume = 0;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = false;
                    }
                    break;

                case 6:
                    soundSetup.volume = 1;
                    vibrationSetup.volume = 1;
                    visualSetupMesh = visualSetup.GetComponentsInChildren<MeshRenderer>();
                    foreach (MeshRenderer mesh in visualSetupMesh)
                    {
                        mesh.enabled = true;
                    }
                    break;
            }
            contactPoint.SetActive(true);
            foreach (ArticulationBody plane in bridgePlanes)
            {
                ArticulationDrive drive = plane.xDrive;
                switch (sequence[sequenceCounter])
                {
                    case 0:
                        soundSetup.volume = 0.25f*soundSetup.volume;
                        vibrationSetup.volume = 0.25f*vibrationSetup.volume;
                        drive.stiffness = 2500;
                        drive.damping = 250;
                        break;

                    case 1:
                        soundSetup.volume = 0.50f*soundSetup.volume;
                        vibrationSetup.volume = 0.50f*vibrationSetup.volume;
                        drive.stiffness = 5000;
                        drive.damping = 500;
                        break;

                    case 2:
                        soundSetup.volume = 0.75f*vibrationSetup.volume;
                        vibrationSetup.volume = 0.75f*vibrationSetup.volume;
                        drive.stiffness = 7500;
                        drive.damping = 750;
                        break;

                    default:
                        break;
                }
                plane.xDrive = drive;
            }

            while (!testDone)
            {
                Rigidbody rigidbody = pressure.GetComponent<Rigidbody>();
                float mass = rigidbody.mass;

                GameObject obj = selectableObjects[testPhase];
                Renderer renderer = obj.GetComponent<Renderer>();

                if (mass < 2)
                {
                    if (!released && started)
                    {
                        released = true;
                        started = false;

                        completedTries++;

                        if (testPhase == 0)
                        {
                            testPhase++;
                        }
                        else
                        {
                            testPhase = 0;
                        }
                    }
                }
                else
                {
                    started = true;
                    released = false;
                }

                if (mass >= 50 && !hasReachedOverDone[testPhase])
                {
                    renderer.material = overDoneMaterial;
                    hasReachedOverDone[testPhase] = true;
                }
                else if (mass >= 30 && !hasReachedOverDone[testPhase])
                {
                    renderer.material = doneMaterial;
                }

                if (completedTries >= 2)
                {
                    Debug.Log("Waiting for user to press a number (0–9)...");

                    // Wait for number key press
                    yield return StartCoroutine(WaitForNumberKey());

                    Debug.Log("User picked number: " + pickedNumber);

                }

                yield return null;
            }
        }
        Debug.Log(string.Join(", ", userChoice));

        SaveResultsCsv();
        SaveResultsJson();
    }

    IEnumerator WaitForNumberKey()
    {
        pickedNumber = -1;

        while (!userPicked)
        {
            // Optional: Support for Numpad keys too
            for (KeyCode key = KeyCode.Alpha0; key <= KeyCode.Alpha9; key++)
            {
                if (Input.GetKeyDown(key))
                {
                    pickedNumber = key - KeyCode.Alpha0;
                    userPicked = true;
                    sequenceCounter++;
                    testDone = true;
                    userChoice.Add(pickedNumber);
                    yield break;
                }
            }

            yield return null;
        }
    }
    
    void SaveResultsJson()
    {
        var data = new SessionData
        {
            userChoice = new List<float>(userChoice),
            sequence = new List<int>(sequence),
            conditions = conditions,
            build = Application.version,
            participant_id = participant_id
        };

        string json = JsonUtility.ToJson(data, true);
        string path = Path.Combine(Application.persistentDataPath, $"results_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        File.WriteAllText(path, json, Encoding.UTF8);
        Debug.Log($"Saved JSON to: {path}");
    }

    void SaveResultsCsv()
    {
        // Per-trial rows aligned with full experiment sequence
        var sb = new StringBuilder();
        sb.AppendLine("trialIndex,sequence,condition,userChoice");

        int trialCount = sequence.Count;
        for (int i = 0; i < trialCount; i++)
        {
            int seqVal = sequence[i];
            int condIdx = Mathf.Clamp(i / 30, 0, Mathf.Max(conditions.Length - 1, 0));
            int condVal = (conditions.Length > 0) ? conditions[condIdx] : -1;
            string userPickStr = (i < userChoice.Count) ? userChoice[i].ToString() : "";
            sb.AppendLine($"{i},{seqVal},{condVal},{userPickStr}");
        }

        // Add conditions order as footer for reference
        sb.AppendLine();
        sb.Append("conditions_order,");
        sb.AppendLine(string.Join(",", conditions));

        string path = Path.Combine(Application.persistentDataPath, $"results_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        Debug.Log($"Saved CSV to: {path}");
    }
}
