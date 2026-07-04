using System.Collections.Generic;
using UnityEngine;

// VORTEX DROP — a one-control 3D Helix-drop where the tower is a living VORTEX.
// The ONLY control is ROTATE (←/→ · A/D · drag / touch). A glowing ball bounces on the front of a spiral
// tower; thread it through each ring's GAP to plunge deeper. The distinct core (vs the other helix games —
// helix-smash: fireball smash-through / prism-helix: colour-lock / magma-dive: rising-lava race): EVERY RING
// SPINS ON ITS OWN, alternating CW/CCW and faster with depth = a churning vortex. You don't align a static
// slot — you TIME/LEAD your rotation against the swirling rings so the GAP sweeps under the ball at the exact
// landing instant. Nail consecutive gaps and the ball PLUNGES through many rings in one fall = a rising combo
// multiplier and a screen-accelerating dive. Land on a SAFE wedge = a harmless bounce (chain resets). Land on
// a red DANGER wedge (always placed opposite the gap, so aiming the opening is fair) = WIPEOUT.
//
// Pure-Transform: no Rigidbody/colliders. Rings are Transform-rotated wedge banks; every hit is an angular
// test at the front contact in each ring's own rotating frame (WebGL-safe with engine stripping disabled).
// Rolling ring window (destroyed above/below) keeps it 60fps and leak-free. Coexists with Juice & AutoShot.
public class VortexDrop : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__VortexDrop");
        go.AddComponent<VortexDrop>();
        DontDestroyOnLoad(go);
    }

    // ---------------------------------------------------------------- tuning
    const float R_OUT = 2.15f;             // ring outer radius
    const float R_IN = 0.55f;              // ring inner radius
    const float R_MID = (R_OUT + R_IN) * 0.5f;
    const float R_BALL = 1.72f;            // ball orbit radius (on the front, azimuth 0)
    const float RING_SPACING = 1.55f;      // vertical gap between rings
    const int   SEG_STEP = 5;              // wedge granularity (deg)
    const float GRAVITY = 24f;
    const float BOUNCE_VY = 8.0f;          // bounce impulse (height ~1.33 < spacing => never re-hits ring above)
    const float MAX_FALL = -15f;
    const float ROT_KEY = 175f;            // key / pointer rotate speed (deg/s)
    const float PERF_FRAC = 0.34f;         // |offset| < gapHalf*this => PERFECT centre thread
    const int   AHEAD = 7;                 // rings generated below the ball

    // ---------------------------------------------------------------- scene refs
    Transform camT; Camera camComp;
    Transform ballT; Material ballMat; Transform ballGlowT;
    Transform spineT;
    TextMesh hudScore, hudBest, hudDepth, comboText, bannerText, dbg;

    Material[] safePal;                    // per-depth vivid ring colours
    Material dangerMat, postMat, spineMat, bgMat, ballBaseMat;

    // ---------------------------------------------------------------- ring model
    class Ring
    {
        public int index;
        public float yLevel;
        public Transform t;                // rotating parent (spins about Y)
        public float dir, spin, phase;     // theta = towerOffset + dir*spin*gTime + phase
        public float gapCenter, gapHalf;   // local gap (deg)
        public float[] dangerC; public float dangerHalf;
        public bool passed;                // fell through already this descent
        public Material mat;
    }
    readonly Dictionary<int, Ring> rings = new Dictionary<int, Ring>();

    // ---------------------------------------------------------------- run state
    enum State { Playing, Dead }
    State state = State.Playing;

    float ballY, vy;                       // pure-Transform vertical motion
    int depth;                             // ring index the ball is currently resolving (resting/next)
    int maxDepth;
    int score, best, combo, bestCombo;
    int nextMilestone = 10;
    float towerOffset;                     // player rotation applied to all rings
    float gTime;
    bool attract = true;
    bool showDbg;

    float camY;                            // smoothed camera focus height
    float fov = 52f;
    float ballSquash;                      // decaying squash kick on bounce
    float comboFlash;
    float lastGapOff = 999f;               // last pass centre offset (for PERFECT)
    string lastClass = "-";

    // HUD layout
    float hudScale = 1f, halfH = 2.7f, halfW = 4.6f;
    const float HUD_Z = 6.5f;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mf in FindObjectsByType<MeshFilter>(FindObjectsSortMode.None))
            if (mf.gameObject.name == "Cube" || mf.gameObject.name == "Sphere") Destroy(mf.gameObject);

        best = PlayerPrefs.GetInt("vortexdrop_best", 0);
        bestCombo = PlayerPrefs.GetInt("vortexdrop_bestcombo", 0);

        BuildMaterials();
        BuildEnvironment();
        BuildCamera();
        BuildBall();
        BuildHud();
        ResetGame();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.35f, bool emissive = false, float emi = 0.9f, float alpha = 1f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        c.a = alpha;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor")) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", c * emi); }
        if (alpha < 1f) SetTransparent(m, c);
        return m;
    }

    static void SetTransparent(Material m, Color c)
    {
        if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
        if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
    }

    static GameObject Prim(PrimitiveType pt, Transform parent, Vector3 lpos, Vector3 lscale, Material shared)
    {
        var g = GameObject.CreatePrimitive(pt);
        var col = g.GetComponent<Collider>(); if (col != null) Destroy(col);
        g.transform.SetParent(parent, false);
        g.transform.localPosition = lpos;
        g.transform.localScale = lscale;
        g.GetComponent<Renderer>().sharedMaterial = shared;
        return g;
    }

    void BuildMaterials()
    {
        safePal = new Material[]
        {
            Mat(new Color(0.20f, 0.80f, 1.00f), 0.15f, 0.55f, true, 0.55f), // cyan
            Mat(new Color(0.55f, 0.45f, 1.00f), 0.15f, 0.55f, true, 0.55f), // violet
            Mat(new Color(1.00f, 0.40f, 0.78f), 0.15f, 0.55f, true, 0.55f), // pink
            Mat(new Color(1.00f, 0.72f, 0.28f), 0.15f, 0.55f, true, 0.55f), // amber
            Mat(new Color(0.35f, 0.95f, 0.65f), 0.15f, 0.55f, true, 0.55f), // green
            Mat(new Color(0.30f, 0.62f, 1.00f), 0.15f, 0.55f, true, 0.55f), // blue
        };
        dangerMat = Mat(new Color(0.95f, 0.12f, 0.16f), 0.10f, 0.4f, true, 1.4f);
        postMat   = Mat(new Color(1.00f, 0.98f, 0.55f), 0.2f, 0.8f, true, 1.8f);
        spineMat  = Mat(new Color(0.55f, 0.85f, 1.00f, 0.30f), 0f, 0.6f, true, 1.2f, 0.30f);
        bgMat     = Mat(new Color(0.05f, 0.06f, 0.12f), 0f, 0.05f);
        ballBaseMat = Mat(new Color(0.95f, 1.00f, 1.00f), 0.1f, 0.8f, true, 1.6f);
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.9f, 0.94f, 1f);
        sun.intensity = 1.15f;
        sun.transform.rotation = Quaternion.Euler(48f, -24f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.22f, 0.28f, 0.44f);
        RenderSettings.ambientEquatorColor = new Color(0.14f, 0.17f, 0.28f);
        RenderSettings.ambientGroundColor = new Color(0.05f, 0.06f, 0.10f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.12f);
        RenderSettings.fogStartDistance = 10f;
        RenderSettings.fogEndDistance = 30f;

        var back = Prim(PrimitiveType.Cube, null, Vector3.zero, new Vector3(90f, 120f, 0.6f), bgMat);
        back.transform.position = new Vector3(0, 0f, 7.5f);

        // central glowing spine of the vortex
        var spine = Prim(PrimitiveType.Cylinder, null, Vector3.zero, new Vector3(0.34f, 60f, 0.34f), spineMat);
        spineT = spine.transform;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.03f, 0.04f, 0.09f);
        camComp.fieldOfView = fov;
        camComp.farClipPlane = 140f;
        cgo.AddComponent<AudioListener>();
        camT = cgo.transform;
    }

    void UpdateCameraRig()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        // zoom out for narrow (portrait) screens so the full ring stays framed
        float z = Mathf.Clamp(1.55f / aspect, 1f, 1.85f);
        float dist = 7.2f * z;
        float up = 3.1f * z;
        if (state == State.Playing) camY = Mathf.Lerp(camY, ballY, Mathf.Clamp01(Time.deltaTime * 6f));
        camT.position = new Vector3(0f, camY + up, -dist);
        camT.LookAt(new Vector3(0f, camY - 0.6f, -R_BALL * 0.4f));
        if (spineT != null) spineT.position = new Vector3(0f, camY, 0f);
    }

    // ===================================================================== ball
    void BuildBall()
    {
        ballT = new GameObject("Ball").transform;
        ballMat = new Material(ballBaseMat);
        var body = Prim(PrimitiveType.Sphere, ballT, Vector3.zero, Vector3.one * 0.62f, ballMat);
        body.GetComponent<Renderer>().sharedMaterial = ballMat;
        var glow = Prim(PrimitiveType.Sphere, ballT, Vector3.zero, Vector3.one * 0.9f,
            Mat(new Color(0.4f, 0.95f, 1f, 0.28f), 0f, 0.7f, true, 1.4f, 0.28f));
        ballGlowT = glow.transform;
    }

    void PlaceBall()
    {
        if (ballT == null) return;
        ballT.position = new Vector3(0f, ballY, -R_BALL);
        float s = 1f + Mathf.Max(0f, ballSquash);
        ballT.localScale = new Vector3(1f + ballSquash * 0.5f, 1f - ballSquash * 0.6f, 1f + ballSquash * 0.5f);
        if (float.IsNaN(ballT.localScale.x)) ballT.localScale = Vector3.one;
    }

    // ===================================================================== ring construction
    Ring MakeRing(int index)
    {
        var r = new Ring { index = index, yLevel = -index * RING_SPACING };
        float t = Mathf.Clamp01(index / 26f);
        r.gapHalf = Mathf.Lerp(52f, 30f, t);
        r.spin = Mathf.Min(18f + index * 4.6f, 138f);
        r.dir = (index % 2 == 0) ? 1f : -1f;
        r.phase = Norm(index * 77.7f);
        r.gapCenter = 0f;                                    // local; variety comes from phase + spin
        r.mat = safePal[index % safePal.Length];

        int dc = index < 4 ? 0 : Mathf.Clamp((index - 4) / 5 + 1, 0, 3);
        r.dangerHalf = 20f;
        if (dc == 0) r.dangerC = new float[0];
        else if (dc == 1) r.dangerC = new float[] { 180f };
        else if (dc == 2) r.dangerC = new float[] { 150f, 210f };
        else r.dangerC = new float[] { 140f, 180f, 220f };

        r.t = new GameObject("Ring" + index).transform;
        r.t.position = new Vector3(0f, r.yLevel, 0f);

        float half = SEG_STEP * 0.5f;
        for (int a = 0; a < 360; a += SEG_STEP)
        {
            float mid = a + half;
            if (AngDiff(mid, r.gapCenter) < r.gapHalf) continue;   // gap => empty
            bool danger = false;
            foreach (float dctr in r.dangerC) if (AngDiff(mid, dctr) < r.dangerHalf) { danger = true; break; }
            float rad = mid * Mathf.Deg2Rad;
            var seg = Prim(PrimitiveType.Cube, r.t,
                new Vector3(Mathf.Sin(rad) * R_MID, 0f, -Mathf.Cos(rad) * R_MID),
                new Vector3(2f * R_MID * Mathf.Sin(half * Mathf.Deg2Rad) * 1.15f, 0.30f, (R_OUT - R_IN)),
                danger ? dangerMat : r.mat);
            seg.transform.localRotation = Quaternion.Euler(0f, mid, 0f);
        }
        // bright posts marking the gap edges
        for (int s = -1; s <= 1; s += 2)
        {
            float edge = (r.gapCenter + s * r.gapHalf) * Mathf.Deg2Rad;
            Prim(PrimitiveType.Sphere, r.t,
                new Vector3(Mathf.Sin(edge) * R_MID, 0f, -Mathf.Cos(edge) * R_MID),
                Vector3.one * 0.34f, postMat);
        }
        return r;
    }

    float RingTheta(Ring r) { return Norm(towerOffset + r.dir * r.spin * gTime + r.phase); }

    void EnsureRings()
    {
        for (int i = Mathf.Max(0, depth - 2); i <= depth + AHEAD; i++)
            if (!rings.ContainsKey(i)) rings[i] = MakeRing(i);
        // cull rings well above the ball
        var kill = new List<int>();
        foreach (var kv in rings) if (kv.Key < depth - 3) kill.Add(kv.Key);
        foreach (int k in kill) { if (rings[k].t != null) Destroy(rings[k].t.gameObject); rings.Remove(k); }
    }

    void ClearRings()
    {
        foreach (var kv in rings) if (kv.Value.t != null) Destroy(kv.Value.t.gameObject);
        rings.Clear();
    }

    // ===================================================================== game lifecycle
    void ResetGame()
    {
        ClearRings();
        state = State.Playing;
        score = 0; combo = 0; depth = 0; maxDepth = 0; nextMilestone = 10;
        towerOffset = 0f; gTime = 0f;
        ballY = RING_SPACING * 0.9f; vy = 0f;
        camY = ballY;
        comboText.text = "";
        hudScore.gameObject.SetActive(true);
        hudBest.gameObject.SetActive(true);
        hudDepth.gameObject.SetActive(true);
        EnsureRings();
        PlaceBall();
        RefreshHud();
        Banner("VORTEX DROP", new Color(0.5f, 0.9f, 1f), 1.1f);
    }

    // ===================================================================== input
    void ReadRotation(float dt, out float delta, out bool anyInput)
    {
        delta = 0f; anyInput = false;

        if (Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.A)) { delta -= ROT_KEY * dt; anyInput = true; }
        if (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D)) { delta += ROT_KEY * dt; anyInput = true; }

        // pointer / touch: hold left/right of centre to rotate that way (speed scales with distance from centre)
        bool down = Input.GetMouseButton(0);
        float px = Input.mousePosition.x;
        if (Input.touchCount > 0)
        {
            var tc = Input.GetTouch(0);
            down = tc.phase != TouchPhase.Ended && tc.phase != TouchPhase.Canceled;
            px = tc.position.x;
        }
        if (down)
        {
            anyInput = true;                                    // any touch/click engages control
            float half = Mathf.Max(1f, Screen.width * 0.5f);
            float t = Mathf.Clamp((px - half) / half, -1f, 1f);
            if (Mathf.Abs(t) < 0.06f) t = 0f;                   // small dead-zone at centre = hold steady
            delta += t * ROT_KEY * dt;
        }
    }

    // ===================================================================== main loop
    void Update()
    {
        float dt = Time.deltaTime; if (dt > 0.05f) dt = 0.05f;
        gTime += dt;

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        float rot; bool anyInput;
        ReadRotation(dt, out rot, out anyInput);
        if (anyInput && attract) attract = false;               // first input takes control

        if (state == State.Playing)
        {
            if (attract) towerOffset = Mathf.LerpAngle(towerOffset, AutoTargetOffset(), Mathf.Clamp01(dt * 9f));
            else towerOffset += rot;

            TickPlaying(dt);
        }
        else TickDead(dt, anyInput);

        // apply ring rotations
        foreach (var kv in rings) kv.Value.t.localRotation = Quaternion.Euler(0f, RingTheta(kv.Value), 0f);

        if (ballSquash > 0f) ballSquash = Mathf.Lerp(ballSquash, 0f, dt * 12f);
        if (comboFlash > 0f) comboFlash -= dt * 2.2f;
        if (ballGlowT != null) ballGlowT.localRotation = Quaternion.Euler(0, gTime * 90f, 0);

        PlaceBall();
        UpdateCameraRig();
        AdjustHud();
        TickBanner(dt);
        if (showDbg) UpdateDbg();
    }

    void TickPlaying(float dt)
    {
        vy -= GRAVITY * dt;
        if (vy < MAX_FALL) vy = MAX_FALL;
        ballY += vy * dt;

        // resolve every ring the ball has descended onto this frame (supports multi-ring plunges)
        int guard = 0;
        while (state == State.Playing && vy < 0f && guard++ < 12)
        {
            Ring r; if (!rings.TryGetValue(depth, out r)) { EnsureRings(); if (!rings.TryGetValue(depth, out r)) break; }
            if (ballY > r.yLevel) break;                         // not yet at this ring

            float contact = RingTheta(r);
            float gapOff = AngDiff(contact, r.gapCenter);
            bool inGap = gapOff < r.gapHalf;
            bool inDanger = false;
            foreach (float dctr in r.dangerC) if (AngDiff(contact, dctr) < r.dangerHalf) { inDanger = true; break; }

            if (inGap) { lastGapOff = gapOff; lastClass = "GAP"; OnPass(r); depth++; EnsureRings(); }
            else if (inDanger) { lastClass = "DANGER"; OnDie(r); }
            else { lastClass = "SAFE"; OnBounce(r); break; }
        }
    }

    void OnPass(Ring r)
    {
        combo++;
        if (combo > bestCombo) { bestCombo = combo; PlayerPrefs.SetInt("vortexdrop_bestcombo", bestCombo); }
        maxDepth = Mathf.Max(maxDepth, r.index + 1);

        int gain = 12 + maxDepth;
        string tag = "";
        Color pop = r.mat.HasProperty("_BaseColor") ? r.mat.GetColor("_BaseColor") : Color.cyan;
        if (lastGapOff < r.gapHalf * PERF_FRAC) { gain += 14; tag = "PERFECT! "; pop = new Color(1f, 0.95f, 0.4f); Juice.Shake(0.10f); }
        float mult = 1f + Mathf.Min(combo, 20) * 0.18f;
        int add = Mathf.RoundToInt(gain * mult);
        score += add;
        if (score > best) { best = score; PlayerPrefs.SetInt("vortexdrop_best", best); }

        Vector3 at = new Vector3(0f, r.yLevel, -R_BALL);
        Juice.Score(at);
        Juice.Pop(at, pop, 10);
        // pentatonic rise with combo (C-D-E-G-A)
        float[] pent = { 523.25f, 587.33f, 659.25f, 783.99f, 880f };
        Juice.Blip(pent[Mathf.Min(combo - 1, pent.Length - 1)] * (combo > 5 ? 2f : 1f), 0.06f, 0.4f);

        if (combo > 1) { comboText.text = tag + "x" + combo + "  +" + add; comboFlash = 1f; }
        else comboText.text = tag + "+" + add;

        if (maxDepth >= nextMilestone)
        {
            int bonus = 100;
            score += bonus; if (score > best) { best = score; PlayerPrefs.SetInt("vortexdrop_best", best); }
            Banner("DEPTH " + nextMilestone + "!   +" + bonus, new Color(1f, 0.85f, 0.35f), 1.1f);
            Juice.Pop(new Vector3(0f, r.yLevel, -R_BALL), new Color(1f, 0.85f, 0.3f), 16);
            Juice.Shake(0.2f);
            nextMilestone += 10;
        }
        RefreshHud();
    }

    void OnBounce(Ring r)
    {
        ballY = r.yLevel;
        vy = BOUNCE_VY;
        ballSquash = 0.35f;
        if (combo > 0) { combo = 0; comboText.text = ""; }
        Juice.Blip(200f, 0.06f, 0.28f);
    }

    void OnDie(Ring r)
    {
        if (state == State.Dead) return;
        state = State.Dead;
        vy = 2.5f;                                              // little pop then fall through
        combo = 0;
        if (score > best) { best = score; PlayerPrefs.SetInt("vortexdrop_best", best); }
        PlayerPrefs.Save();
        Juice.Lose();
        Juice.Pop(new Vector3(0f, r.yLevel, -R_BALL), new Color(1f, 0.3f, 0.3f), 16);
        Juice.Shake(0.4f);
        if (ballMat.HasProperty("_EmissionColor")) ballMat.SetColor("_EmissionColor", new Color(1f, 0.3f, 0.3f) * 1.6f);
        Banner("WIPEOUT\nDEPTH " + maxDepth + "   SCORE " + score + "\nBEST " + best + "\nTAP / R to retry",
               Color.white, 999f, 0.8f);
        comboText.text = "";
        hudScore.gameObject.SetActive(false);
        hudBest.gameObject.SetActive(false);
        hudDepth.gameObject.SetActive(false);
    }

    void TickDead(float dt, bool anyInput)
    {
        vy -= GRAVITY * dt; if (vy < MAX_FALL) vy = MAX_FALL; ballY += vy * dt;   // ball tumbles down the shaft
        if (Input.GetKeyDown(KeyCode.R) || Input.GetMouseButtonDown(0) || anyInput ||
            (Input.touchCount > 0 && Input.GetTouch(0).phase == TouchPhase.Began))
        {
            if (ballMat.HasProperty("_EmissionColor")) ballMat.SetColor("_EmissionColor", new Color(0.95f, 1f, 1f) * 1.6f);
            attract = false;
            ResetGame();
        }
    }

    // ===================================================================== autopilot (keeps the gap of ring[depth] near the front)
    float AutoTargetOffset()
    {
        Ring r; if (!rings.TryGetValue(depth, out r)) return towerOffset;
        // lead the ring's own spin by ~0.12s so the gap is at the front when the ball lands
        float lead = 0.12f;
        float desired = r.gapCenter - (r.dir * r.spin * (gTime + lead) + r.phase);
        return desired;
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor;
        t.alignment = TextAlignment.Center;
        t.transform.SetParent(camT, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.06f, new Color(0.6f, 0.95f, 1f), TextAnchor.UpperLeft);
        hudBest  = MakeText(0.05f, new Color(0.8f, 0.9f, 1f), TextAnchor.UpperRight);
        hudDepth = MakeText(0.05f, new Color(0.9f, 0.95f, 1f), TextAnchor.UpperRight);
        comboText= MakeText(0.06f, new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleCenter);
        bannerText = MakeText(0.11f, Color.white, TextAnchor.MiddleCenter);
        dbg = MakeText(0.038f, new Color(0.6f, 1f, 0.7f), TextAnchor.LowerLeft);
        dbg.gameObject.SetActive(false);
        comboText.text = ""; bannerText.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfW / 5.0f, 0.32f, 1.3f);
        float ix = halfW * 0.94f, iy = halfH * 0.94f;

        hudScore.transform.localPosition = new Vector3(-ix, iy, HUD_Z); hudScore.characterSize = 0.06f * hudScale;
        hudBest.transform.localPosition = new Vector3(ix, iy, HUD_Z); hudBest.characterSize = 0.05f * hudScale;
        hudDepth.transform.localPosition = new Vector3(ix, iy - 0.55f * hudScale, HUD_Z); hudDepth.characterSize = 0.05f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, -halfH * 0.5f, HUD_Z);
        float cf = comboFlash > 0f ? comboFlash : 0f;
        comboText.characterSize = 0.06f * hudScale * (1f + cf * 0.4f);
        dbg.transform.localPosition = new Vector3(-ix, -iy * 0.25f, HUD_Z); dbg.characterSize = 0.038f * hudScale;
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE " + score;
        if (hudBest) hudBest.text = "BEST " + best;
        if (hudDepth) hudDepth.text = "DEPTH " + maxDepth;
    }

    float bannerTimer;
    void Banner(string s, Color c, float dur, float sizeMul = 1f)
    {
        bannerText.transform.localPosition = new Vector3(0f, halfH * 0.5f, HUD_Z);
        bannerText.characterSize = 0.09f * hudScale * sizeMul;
        bannerText.text = s; bannerText.color = c; bannerTimer = dur;
    }

    void TickBanner(float dt)
    {
        if (bannerTimer > 0f && bannerTimer < 900f)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) { bannerText.text = ""; bannerText.color = Color.white; }
        }
    }

    // ===================================================================== helpers
    static float Norm(float deg) { deg %= 360f; if (deg < 0f) deg += 360f; return deg; }
    static float AngDiff(float a, float b)
    {
        float d = Mathf.Abs(Norm(a) - Norm(b)) % 360f;
        return d > 180f ? 360f - d : d;
    }

    void UpdateDbg()
    {
        Ring r; rings.TryGetValue(depth, out r);
        float contact = r != null ? RingTheta(r) : 0f;
        dbg.text = string.Format(
            "state {0} attract {1}\nballY {2:0.00} vy {3:0.0} depth {4} max {5}\ntowerOff {6:0} contact {7:0} gapC {8:0} gapH {9:0}\nlast {10} off {11:0.0} combo {12} score {13}\nspin {14:0} dir {15:+0;-0} fps {16:0}",
            state, attract, ballY, vy, depth, maxDepth,
            Norm(towerOffset), contact, r != null ? r.gapCenter : 0f, r != null ? r.gapHalf : 0f,
            lastClass, lastGapOff, combo, score,
            r != null ? r.spin : 0f, r != null ? r.dir : 0f,
            1f / Mathf.Max(0.0001f, Time.smoothDeltaTime));
    }
}
