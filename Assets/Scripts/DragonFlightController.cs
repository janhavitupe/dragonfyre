using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Rigidbody-based arcade flight for the dragon.
/// W/S pitch, A/D bank (banking turns the dragon), Left Shift boosts.
/// Diving builds speed, climbing bleeds it. All rotation is smoothed so it feels heavy.
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class DragonFlightController : MonoBehaviour
{
    [Header("Speed")]
    [Tooltip("Speed when flying level.")]
    public float cruiseSpeed = 25f;
    [Tooltip("Top speed reached in a full dive.")]
    public float maxDiveSpeed = 45f;
    [Tooltip("Lowest speed reached in a steep climb.")]
    public float minSpeed = 15f;
    [Tooltip("How fast speed builds while diving (units/sec per sec).")]
    public float diveAcceleration = 12f;
    [Tooltip("How fast speed bleeds off while climbing.")]
    public float climbDeceleration = 8f;
    [Tooltip("How fast speed returns to cruise when flying level.")]
    public float levelSettleRate = 4f;
    [Tooltip("Pitch angle (degrees) below which flight counts as level.")]
    public float levelPitchThreshold = 8f;

    [Header("Pitch (W/S)")]
    [Tooltip("Max pitch rate in degrees/sec.")]
    public float pitchRate = 70f;
    [Tooltip("Pitch is clamped to +/- this many degrees so the dragon can't flip.")]
    public float maxPitchAngle = 70f;
    [Tooltip("Higher = snappier pitch response, lower = heavier.")]
    public float pitchSmoothing = 3f;
    [Tooltip("Off: W = nose down, S = nose up (flight-stick style). On: W = nose up.")]
    public bool invertPitch = false;

    [Header("Bank & Turn (A/D)")]
    [Tooltip("Max bank (roll) angle in degrees.")]
    public float maxBankAngle = 50f;
    [Tooltip("Yaw rate in degrees/sec at full bank.")]
    public float turnRate = 60f;
    [Tooltip("Higher = snappier banking, lower = heavier.")]
    public float bankSmoothing = 2.5f;
    [Tooltip("How quickly the final rotation follows the target rotation.")]
    public float rotationSmoothing = 8f;

    [Header("Boost (Left Shift)")]
    [Tooltip("Extra speed added while boosting.")]
    public float boostSpeed = 25f;
    [Tooltip("How long a boost lasts, in seconds.")]
    public float boostDuration = 1.2f;
    [Tooltip("Seconds before boost can be used again (counted from boost start).")]
    public float boostCooldown = 4f;
    [Tooltip("How quickly boost speed ramps in and out.")]
    public float boostRampRate = 6f;

    [Header("Animation (optional)")]
    [Tooltip("Found automatically on this object or its children if left empty.")]
    public Animator animator;
    [Tooltip("Animator state played when climbing or boosting.")]
    public string flapStateName = "Fly";
    [Tooltip("Animator state played when diving or flying level.")]
    public string glideStateName = "Glide";
    [Tooltip("If the controller has a bool parameter with this name, it is set instead of cross-fading states.")]
    public string flappingBoolParameter = "IsFlapping";
    public float animationCrossFade = 0.25f;
    [Tooltip("In level flight, flap in periodic bursts instead of holding a still glide. Dives always glide.")]
    public bool flapInLevelFlight = true;
    [Tooltip("Seconds between the start of each flap burst in level flight.")]
    public float levelFlapInterval = 4f;
    [Tooltip("How long each level-flight flap burst lasts, in seconds.")]
    public float levelFlapDuration = 1.8f;

    // Read-only state, handy for HUD / camera / VFX.
    public float CurrentSpeed => speed + boostBonus;
    public bool IsBoosting => boostTimeLeft > 0f;
    public float BoostCooldownRemaining => Mathf.Max(0f, boostReadyTime - Time.time);
    public float Pitch => pitch;
    public float Bank => roll;

    Rigidbody rb;
    float pitch, yaw, roll;
    float pitchVelocity;
    float speed;
    float boostBonus;
    float boostTimeLeft;
    float boostReadyTime;
    Quaternion smoothedRotation;

    // Input (read in Update, consumed in FixedUpdate)
    float pitchInput, bankInput;
    bool boostRequested;

    // Animation
    bool hasFlapBool, hasFlapState, hasGlideState;
    int flapBoolHash, flapStateHash, glideStateHash;
    bool? lastFlapping;
    float levelFlapTimer;

    void Awake()
    {
        rb = GetComponent<Rigidbody>();
        rb.useGravity = false;
        rb.linearDamping = 0f;
        rb.angularDamping = 0f;
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        rb.constraints = RigidbodyConstraints.FreezeRotation; // we drive rotation ourselves

        if (animator == null) animator = GetComponentInChildren<Animator>();
        CacheAnimatorInfo();
    }

    void Start()
    {
        Vector3 e = transform.eulerAngles;
        yaw = e.y;
        pitch = Mathf.Clamp(Mathf.DeltaAngle(0f, e.x), -maxPitchAngle, maxPitchAngle);
        roll = 0f;
        smoothedRotation = Quaternion.Euler(pitch, yaw, roll);
        speed = cruiseSpeed;
        boostReadyTime = 0f;
    }

    void Update()
    {
        var kb = Keyboard.current;
        pitchInput = 0f;
        bankInput = 0f;
        if (kb != null)
        {
            // +1 = nose down
            if (kb.wKey.isPressed) pitchInput += 1f;
            if (kb.sKey.isPressed) pitchInput -= 1f;
            if (invertPitch) pitchInput = -pitchInput;

            // +1 = bank right
            if (kb.dKey.isPressed) bankInput += 1f;
            if (kb.aKey.isPressed) bankInput -= 1f;

            if (kb.leftShiftKey.wasPressedThisFrame || kb.rightShiftKey.wasPressedThisFrame)
                boostRequested = true;
        }

        UpdateAnimation();
    }

    void FixedUpdate()
    {
        float dt = Time.fixedDeltaTime;

        // --- Pitch: smooth the pitch *rate* for a heavy feel, then clamp ---
        pitchVelocity = Mathf.Lerp(pitchVelocity, pitchInput * pitchRate, 1f - Mathf.Exp(-pitchSmoothing * dt));
        pitch += pitchVelocity * dt;
        if (Mathf.Abs(pitch) >= maxPitchAngle)
        {
            pitch = Mathf.Clamp(pitch, -maxPitchAngle, maxPitchAngle);
            pitchVelocity = 0f;
        }

        // --- Bank: ease toward target roll; the bank itself drives the turn ---
        float targetRoll = -bankInput * maxBankAngle; // positive Z roll = left wing down
        roll = Mathf.Lerp(roll, targetRoll, 1f - Mathf.Exp(-bankSmoothing * dt));
        float bankAmount = maxBankAngle > 0.01f ? -roll / maxBankAngle : 0f; // -1..1, + = right
        yaw += bankAmount * turnRate * dt;

        Quaternion targetRotation = Quaternion.Euler(pitch, yaw, roll);
        smoothedRotation = Quaternion.Slerp(smoothedRotation, targetRotation, 1f - Mathf.Exp(-rotationSmoothing * dt));
        rb.MoveRotation(smoothedRotation);

        // --- Speed from pitch: dive speeds up, climb slows down, level settles to cruise ---
        float pitchFactor = maxPitchAngle > 0.01f ? pitch / maxPitchAngle : 0f; // + = diving
        float targetSpeed, rate;
        if (pitch > levelPitchThreshold)
        {
            targetSpeed = Mathf.Lerp(cruiseSpeed, maxDiveSpeed, pitchFactor);
            rate = diveAcceleration * Mathf.Max(0.25f, pitchFactor);
            if (speed > targetSpeed) rate = levelSettleRate; // shallow dive after steep one
        }
        else if (pitch < -levelPitchThreshold)
        {
            targetSpeed = Mathf.Lerp(cruiseSpeed, minSpeed, -pitchFactor);
            rate = climbDeceleration * Mathf.Max(0.25f, -pitchFactor);
            if (speed < targetSpeed) rate = levelSettleRate;
        }
        else
        {
            targetSpeed = cruiseSpeed;
            rate = levelSettleRate;
        }
        speed = Mathf.Clamp(Mathf.MoveTowards(speed, targetSpeed, rate * dt), minSpeed, maxDiveSpeed);

        // --- Boost ---
        if (boostRequested)
        {
            boostRequested = false;
            if (Time.time >= boostReadyTime)
            {
                boostTimeLeft = boostDuration;
                boostReadyTime = Time.time + boostCooldown;
            }
        }
        if (boostTimeLeft > 0f) boostTimeLeft -= dt;
        float boostTarget = boostTimeLeft > 0f ? boostSpeed : 0f;
        boostBonus = Mathf.Lerp(boostBonus, boostTarget, 1f - Mathf.Exp(-boostRampRate * dt));

        // --- Move ---
        rb.linearVelocity = (smoothedRotation * Vector3.forward) * (speed + boostBonus);
        rb.angularVelocity = Vector3.zero;
    }

    void CacheAnimatorInfo()
    {
        hasFlapBool = hasFlapState = hasGlideState = false;
        if (animator == null || animator.runtimeAnimatorController == null) return;

        if (!string.IsNullOrEmpty(flappingBoolParameter))
        {
            flapBoolHash = Animator.StringToHash(flappingBoolParameter);
            foreach (var p in animator.parameters)
                if (p.nameHash == flapBoolHash && p.type == AnimatorControllerParameterType.Bool) { hasFlapBool = true; break; }
        }
        flapStateHash = Animator.StringToHash(flapStateName);
        glideStateHash = Animator.StringToHash(glideStateName);
        hasFlapState = animator.HasState(0, flapStateHash);
        hasGlideState = animator.HasState(0, glideStateHash);
    }

    void UpdateAnimation()
    {
        if (animator == null || !animator.isActiveAndEnabled) return;
        if (!hasFlapBool && !(hasFlapState && hasGlideState)) return;

        bool climbing = pitch < -levelPitchThreshold;
        bool diving = pitch > levelPitchThreshold;
        bool flapping = climbing || IsBoosting;
        if (!flapping && !diving && flapInLevelFlight && levelFlapInterval > 0f)
        {
            levelFlapTimer += Time.deltaTime;
            flapping = (levelFlapTimer % levelFlapInterval) < levelFlapDuration;
        }
        else
        {
            levelFlapTimer = 0f; // next level stretch starts with a flap burst
        }
        if (lastFlapping.HasValue && lastFlapping.Value == flapping) return;
        lastFlapping = flapping;

        if (hasFlapBool)
            animator.SetBool(flapBoolHash, flapping);
        else
            animator.CrossFadeInFixedTime(flapping ? flapStateHash : glideStateHash, animationCrossFade, 0);
    }

    void OnValidate()
    {
        minSpeed = Mathf.Max(0f, minSpeed);
        cruiseSpeed = Mathf.Max(minSpeed, cruiseSpeed);
        maxDiveSpeed = Mathf.Max(cruiseSpeed, maxDiveSpeed);
        maxPitchAngle = Mathf.Clamp(maxPitchAngle, 1f, 89f);
    }
}
