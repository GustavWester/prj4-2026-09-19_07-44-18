using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine.Tilemaps;

/// <summary>
/// Universal behaviour for all enemies: movement + attacking.
/// All tunable numbers (health, moveSpeed, ranges, cooldown, damage) come from
/// the assigned EnemyStatsSO asset — this script just reads them and pushes
/// max health to the ResourceController.
/// Movement is picked via a dropdown enum so you can reuse this one
/// script across many enemy types just by swapping the EnemyStats
/// asset and inspector values on prefab variants.
///
/// - EnemyClass.Ranged uses attackPatterns (BulletPatternSO), gated by
///   stats.attackRange.
/// - EnemyClass.Melee ignores attackPatterns and instead deals contact
///   damage to the player when within stats.attackRange, on cooldown.
/// </summary>
// kører før ResourceController.Awake (ligesom PlayerManager), så SetMaxHealth ikke skriver til NetworkVariable før spawn
[DefaultExecutionOrder(-100)]
[RequireComponent(typeof(Rigidbody2D))]
public class EnemyController : NetworkBehaviour
{
    public enum MovementPattern
    {
        Stationary,
        Linear,       // flies in one fixed direction, e.g. straight down the screen
        Waypoints,    // patrols a list of points, looping
        Orbit,        // circles around a center point
        Sine,         // moves along a direction while weaving side to side
        ChasePlayer,  // moves straight at the player (only within detectionRange)
        KeepDistance  // approaches/retreats to sit at a preferred range
    }

    [Header("Stats")]
    public EnemyStatsSO stats;

    /// <summary>Bossens titel, ellers fjendens navn. Bruges til "Killed by" på game over-sedlen.</summary>
    public string DisplayName => stats == null ? name : string.IsNullOrEmpty(stats.bossTitle) ? stats.enemyName : stats.bossTitle;

    [Header("Targeting")]
    private Transform player; // nærmeste spiller, findes på ny hver FixedUpdate
    private Collider2D room;  // rummet fjenden starter i. Den angriber kun spillere der står i det (null = alle)
    public Transform firePoint; // only needed for Ranged

    [Header("Movement pattern")]
    public MovementPattern movementPattern = MovementPattern.Linear;

    [Header("Linear settings")]
    public Vector2 linearDirection = Vector2.down;

    [Header("Waypoints settings")]
    public Transform[] waypoints;
    public float waypointReachedDistance = 0.2f;
    private int waypointIndex;

    [Header("Orbit settings")]
    public Transform orbitCenter;
    public float orbitRadius = 3f;
    public float orbitAngularSpeedDeg = 60f;
    private float orbitAngleDeg;

    [Header("Sine / weave settings")]
    public Vector2 sineForwardDirection = Vector2.down;
    public float sineAmplitude = 1.5f;
    public float sineFrequency = 2f;
    private float sineTimer;
    private Vector3 sineOrigin;

    [Header("Keep-distance settings")]
    public float distanceTolerance = 0.5f;

    // ChasePlayer uden udsyn: gitter over rummet (1 celle = 1 tile), og BFS til nærmeste tile med udsyn
    private bool[,] walkable;
    private Vector2 gridOrigin;
    private Vector2? pathStep; // midten af næste celle på vejen
    private float repathTimer;
    private const float RepathInterval = 0.25f;
    private Vector2 bodySize;    // til HasLos' BoxCast
    private Vector2 bodyOffset;  // kroppens collider sidder ved fødderne, ikke på pivot

    [Header("Ranged attack")]
    public List<BulletPatternSO> attackPatterns;
    public bool randomizePatternOrder = true;
    [Tooltip("Small random +/- added to stats.attackCooldown each time, so enemies of the same type don't all fire in sync.")]
    public float attackCooldownJitter = 0.3f;

    [Header("Boss")]
    [Tooltip("Slå fra på bosser, så de ikke bliver stun-locket af Hurt-animationen ved hvert hit.")]
    [SerializeField] private bool flinchOnHit = true;
    // sættes af fx KnightBossPhases, så en fase kan gøre fjenden hurtigere uden at ændre det delte EnemyStatsSO
    [HideInInspector] public float speedMultiplier = 1f;
    [HideInInspector] public float cooldownMultiplier = 1f;
    /// <summary>Den spiller fjenden jager lige nu (kun sat på hosten).</summary>
    public Transform Target => player;

    private Rigidbody2D rb;
    private int patternIndex;
    private Animator animator;             // optional: only animated enemies (e.g. goblins) have one
    private SpriteRenderer spriteRenderer;
    private ResourceController resources;
    private bool IsDead => resources != null && resources.IsDead;
    private NetworkAnimator netAnimator;
    private readonly NetworkVariable<bool> netFlipX = new();
    // AI, angreb og skade kører kun på hosten (eller offline)
    private bool RunsAI => !IsSpawned || IsServer;

    // NetworkAnimator.SetTrigger giver fejl når vi ikke er online
    private void SetTrigger(string trigger)
    {
        if (IsSpawned) netAnimator.SetTrigger(trigger);
        else animator.SetTrigger(trigger);
    }

    /// <summary>Står punktet i mit rum? (null-rum = overalt). Samme regel for hvem jeg angriber og hvem der kan skade mig.</summary>
    public bool InMyRoom(Vector2 p) => room == null || room.OverlapPoint(p);

    private void FindNearestPlayer()
    {
        //  søger alle spillere hver physics-frame, fint med få fjender 
        player = null;
        float best = float.MaxValue;
        foreach (GameObject p in GameObject.FindGameObjectsWithTag("Player"))
        {
            if (!InMyRoom(p.transform.position)) continue; // ikke i mit rum endnu
            if (p.TryGetComponent(out ResourceController r) && r.IsDead) continue; // døde spillere jagtes ikke
            float d = ((Vector2)p.transform.position - rb.position).sqrMagnitude;
            if (d < best) { best = d; player = p.transform; }
        }
    }

    private void Awake()
    {
        rb = GetComponent<Rigidbody2D>();
        animator = GetComponent<Animator>();
        spriteRenderer = GetComponent<SpriteRenderer>();
        resources = GetComponent<ResourceController>();
        netAnimator = GetComponent<NetworkAnimator>();
        if (resources != null)
        {
            if (stats != null) resources.SetMaxHealth(Mathf.RoundToInt(stats.Health * LevelSettings.EnemyHealthMultiplier));
            if (animator != null && flinchOnHit)
                resources.onDamaged.AddListener(() => { if (RunsAI && !resources.IsDead) SetTrigger("Hurt"); });
            resources.onDeath.AddListener(() =>
            {
                if (!RunsAI) return; // hosten afspiller døden og fjerner fjenden for alle
                // fjenden fjernes når death-animationen er færdig, eller med det samme hvis den ikke har en (fx RedWizard)
                float delay = 0f;
                if (animator != null)
                {
                    SetTrigger("Death");
                    AnimationClip death = System.Array.Find(animator.runtimeAnimatorController.animationClips, c => c.name == "Death");
                    if (death != null) delay = death.length;
                }
                if (IsSpawned) StartCoroutine(DespawnAfter(delay));
                else Destroy(gameObject, delay); // offline
            });
        }

        sineOrigin = transform.position;
        orbitAngleDeg = Random.Range(0f, 360f); // stagger multiple orbiters
    }

    // Destroy() på hosten fjerner ikke scene-placerede fjender hos klienterne, Despawn() gør.
    // Scene-placerede må ikke slettes (Netcode-advarsel), så de despawnes og skjules i OnNetworkDespawn.
    private IEnumerator DespawnAfter(float delay)
    {
        yield return new WaitForSeconds(delay);
        NetworkObject.Despawn(!NetworkObject.InScenePlaced);
    }

    // kører på alle maskiner; kun døde fjender skjules, så de ikke forsvinder når hosten lukker
    public override void OnNetworkDespawn()
    {
        if (IsDead && NetworkObject.InScenePlaced) gameObject.SetActive(false);
        base.OnNetworkDespawn();
    }

    private void Start()
    {
        room = RoomVisibility.RoomAt(transform.position);
        // kroppen = den faste collider, ikke fx Mimics trigger-cirkel. Lidt mindre, så berøring ikke tæller som blokeret
        Collider2D col = System.Array.Find(GetComponents<Collider2D>(), c => !c.isTrigger);
        if (col != null)
        {
            bodySize = col.bounds.size * 0.9f;
            bodyOffset = (Vector2)col.bounds.center - rb.position;
        }
        if (movementPattern == MovementPattern.ChasePlayer) BuildGrid();
        if (stats == null)
        {
            Debug.LogWarning($"{name}: no EnemyStatsSO assigned — falling back to default speeds/ranges.");
        }

        if (stats != null && stats.classSo == ClassSO.Ranged
            && attackPatterns != null && attackPatterns.Count > 0 && firePoint != null)
        {
            StartCoroutine(RangedAttackLoop());
        }
        else if (stats != null && stats.classSo == ClassSO.Melee)
        {
            StartCoroutine(MeleeAttackLoop());
        }
    }

    private float MoveSpeed => (stats != null ? stats.moveSpeed : 3f) * speedMultiplier;
    private float DetectionRange => stats != null ? stats.detectionRange : 6f;
    private float AttackRange => stats != null ? stats.attackRange : 1.5f;
    private float AttackCooldown => (stats != null ? stats.attackCooldown : 1f) * cooldownMultiplier;

    private void FixedUpdate()
    {
        if (!RunsAI)
        {
            if (spriteRenderer != null) spriteRenderer.flipX = netFlipX.Value;
            return; // position og animation kommer fra hosten
        }
        FindNearestPlayer();

        if (IsDead)
        {
            rb.linearVelocity = Vector2.zero;
            return;
        }

        switch (movementPattern)
        {
            case MovementPattern.Stationary:
                rb.linearVelocity = Vector2.zero;
                break;
            case MovementPattern.Linear:
                MoveLinear();
                break;
            case MovementPattern.Waypoints:
                MoveWaypoints();
                break;
            case MovementPattern.Orbit:
                MoveOrbit();
                break;
            case MovementPattern.Sine:
                MoveSine();
                break;
            case MovementPattern.ChasePlayer:
                MoveChasePlayer();
                break;
            case MovementPattern.KeepDistance:
                MoveKeepDistance();
                break;
        }

        // Orbit/Sine move via MovePosition, so velocity stays 0 and they animate as Idle
        if (animator != null) animator.SetFloat("Speed", rb.linearVelocity.magnitude);
        // kig på spilleren når den er opdaget, ellers i gå-retningen
        bool seesPlayer = player != null && Vector2.Distance(rb.position, player.position) <= DetectionRange;
        float faceX = seesPlayer ? player.position.x - rb.position.x : rb.linearVelocity.x;
        if (spriteRenderer != null && faceX != 0f) spriteRenderer.flipX = faceX < 0f; // venstre spejles
         if (IsSpawned && spriteRenderer != null) netFlipX.Value = spriteRenderer.flipX;

    }

    // ---------------------------------------------------------------
    // Movement patterns
    // ---------------------------------------------------------------
    private void MoveLinear()
    {
        rb.linearVelocity = linearDirection.normalized * MoveSpeed;
    }

    private void MoveWaypoints()
    {
        if (waypoints == null || waypoints.Length == 0)
        {
            rb.linearVelocity = Vector2.zero;
            return;
        }

        Transform target = waypoints[waypointIndex];
        Vector2 dir = (Vector2)target.position - rb.position;

        if (dir.magnitude <= waypointReachedDistance)
        {
            waypointIndex = (waypointIndex + 1) % waypoints.Length;
            return;
        }

        rb.linearVelocity = dir.normalized * MoveSpeed;
    }

    private void MoveOrbit()
    {
        Vector2 center = orbitCenter != null ? (Vector2)orbitCenter.position : Vector2.zero;

        orbitAngleDeg += orbitAngularSpeedDeg * Time.fixedDeltaTime;
        float rad = orbitAngleDeg * Mathf.Deg2Rad;
        Vector2 targetPos = center + new Vector2(Mathf.Cos(rad), Mathf.Sin(rad)) * orbitRadius;

        rb.MovePosition(targetPos);
    }

    private void MoveSine()
    {
        sineTimer += Time.fixedDeltaTime;

        Vector2 forward = sineForwardDirection.normalized;
        Vector2 perpendicular = new Vector2(-forward.y, forward.x);

        Vector3 forwardOffset = (Vector3)(forward * MoveSpeed * sineTimer);
        float weave = Mathf.Sin(sineTimer * sineFrequency) * sineAmplitude;
        Vector3 sideOffset = (Vector3)(perpendicular * weave);

        rb.MovePosition(sineOrigin + forwardOffset + sideOffset);
    }

    private void MoveChasePlayer()
    {
        if (player == null || Vector2.Distance(rb.position, player.position) > DetectionRange)
        {
            rb.linearVelocity = Vector2.zero;
            return;
        }

        Vector2 dir = (Vector2)player.position - rb.position;
        // melee stopper lidt inden for attackRange i stedet for at skubbe ind i spilleren
        bool isMelee = stats != null && stats.classSo == ClassSO.Melee;
        if (!EnemyAIMath.ShouldChase(dir.magnitude, DetectionRange, isMelee, AttackRange))
        {
            rb.linearVelocity = Vector2.zero;
            return;
        }

        // har fjenden selv udsyn går den direkte, ellers mod nærmeste tile med udsyn
        if (walkable != null && !HasLos(rb.position, player.position))
        {
            repathTimer -= Time.fixedDeltaTime;
            if (pathStep == null || repathTimer <= 0f || Vector2.Distance(rb.position, pathStep.Value) < 0.1f)
            {
                repathTimer = RepathInterval;
                pathStep = NextPathStep();
            }
            if (pathStep != null) dir = pathStep.Value - rb.position;
        }
        else pathStep = null;

        rb.linearVelocity = dir.normalized * MoveSpeed;
    }

    // alt fast og statisk spærrer: tilemap-vægge, dekorationer, braziers, kister. Spillere/fjender har dynamisk Rigidbody2D, rum er triggere
    private static bool IsWall(Collider2D c) =>
        !c.isTrigger && (c.attachedRigidbody == null || c.attachedRigidbody.bodyType == RigidbodyType2D.Static);

    // fri bane for fjendens krop (ikke bare en tynd streg), så den ikke hænger på hjørner
    private bool HasLos(Vector2 from, Vector2 to) =>
        !System.Array.Exists(Physics2D.BoxCastAll(from + bodyOffset, bodySize, 0f, to - from, Vector2.Distance(from, to)), hit => IsWall(hit.collider));

    private Vector2 CellCenter(int x, int y) => gridOrigin + new Vector2(x + 0.5f, y + 0.5f);

    // ponytail: gitteret bygges én gang, så døre/vægge der ændrer sig under spillet ses ikke. Byg om ved ændring hvis det bliver nødvendigt
    private void BuildGrid()
    {
        if (room == null) return; // uden rum jager fjenden bare direkte
        Bounds b = room.bounds;
        // BFS-celler skal ligge præcis på tiles, ellers kan en "fri" celle overlappe en krukke
        Tilemap tm = FindAnyObjectByType<TilemapCollider2D>()?.GetComponent<Tilemap>();
        gridOrigin = tm != null ? (Vector2)tm.CellToWorld(tm.WorldToCell(b.min))
                                : new Vector2(Mathf.Floor(b.min.x), Mathf.Floor(b.min.y));
        int w = Mathf.CeilToInt(b.max.x - gridOrigin.x), h = Mathf.CeilToInt(b.max.y - gridOrigin.y);
        walkable = new bool[w, h];
        for (int x = 0; x < w; x++)
            for (int y = 0; y < h; y++)
            {
                Vector2 c = CellCenter(x, y);
                walkable[x, y] = room.OverlapPoint(c) && !System.Array.Exists(Physics2D.OverlapPointAll(c), IsWall);
            }
    }

    private Vector2? NextPathStep()
    {
        // cellerne er hvor kroppens midte skal stå, så der regnes med bodyOffset frem og tilbage
        Vector2 body = rb.position + bodyOffset;
        int sx = Mathf.FloorToInt(body.x - gridOrigin.x), sy = Mathf.FloorToInt(body.y - gridOrigin.y);
        Vector2 target = player.position;
        var step = EnemyAIMath.NextStepTowardLos(walkable, sx, sy, (x, y) => HasLos(CellCenter(x, y) - bodyOffset, target));
        return step == null ? (Vector2?)null : CellCenter(step.Value.x, step.Value.y) - bodyOffset;
    }

    private void MoveKeepDistance()
    {
        if (player == null || Vector2.Distance(rb.position, player.position) > DetectionRange)
        {
            rb.linearVelocity = Vector2.zero;
            return;
        }

        Vector2 toPlayer = (Vector2)player.position - rb.position;
        // sit just inside attack range by default: 1 = approach, -1 = retreat, 0 = hold
        int direction = EnemyAIMath.KeepDistanceStep(toPlayer.magnitude, AttackRange, distanceTolerance);
        rb.linearVelocity = toPlayer.normalized * MoveSpeed * direction;
    }

    // ---------------------------------------------------------------
    // Ranged attack (bullet patterns), gated by stats.attackRange
    // ---------------------------------------------------------------
    private IEnumerator RangedAttackLoop()
    {
        while (true)
        {
            float jitter = Random.Range(-attackCooldownJitter, attackCooldownJitter);
            yield return new WaitForSeconds(EnemyAIMath.AttackInterval(AttackCooldown, jitter));

            if (!RunsAI || player == null || Vector2.Distance(transform.position, player.position) > AttackRange)
                continue;

            if (IsDead) yield break;

            // med Animator skyder AttackHit() (Animation Event) på det rigtige frame
            if (animator != null) { SetTrigger("Attack"); continue; }

            BulletPatternSO pattern = PickPattern();
            if (pattern != null)
                yield return StartCoroutine(RunPattern(pattern));
        }
    }

    private BulletPatternSO PickPattern()
    {
        if (attackPatterns == null || attackPatterns.Count == 0) return null;

        if (randomizePatternOrder)
            return attackPatterns[Random.Range(0, attackPatterns.Count)];

        BulletPatternSO next = attackPatterns[patternIndex];
        patternIndex = BulletPatternMath.NextIndex(patternIndex, attackPatterns.Count);
        return next;
    }

    /// <summary>Skyder et mønster fra attackPatterns (kun hosten). Bruges af bosser, der vælger angreb selv.</summary>
    public void FirePattern(BulletPatternSO pattern)
    {
        if (RunsAI && pattern != null && attackPatterns != null && attackPatterns.Contains(pattern)) StartCoroutine(RunPattern(pattern));
    }

    // uden firePoint skydes der fra midten af fjenden
    private Vector2 FireOrigin => firePoint != null ? (Vector2)firePoint.position : (Vector2)transform.position;

    private IEnumerator RunPattern(BulletPatternSO pattern)
    {
        for (int volley = 0; volley < pattern.volleys; volley++)
        {
            switch (pattern.type)
            {
                case BulletPatternSO.PatternType.RadialBurst:
                    FireRadialBurst(pattern, extraRotationOffset: 0f);
                    break;

                case BulletPatternSO.PatternType.Spiral:
                    FireRadialBurst(pattern, extraRotationOffset: BulletPatternMath.SpiralOffset(volley, pattern.spiralRotationSpeedDeg));
                    break;

                case BulletPatternSO.PatternType.AimedSpread:
                    FireAimedSpread(pattern);
                    break;

                case BulletPatternSO.PatternType.Curtain:
                    FireCurtain(pattern);
                    break;
            }

            yield return new WaitForSeconds(pattern.delayBetweenVolleys);
        }
    }

    private void FireRadialBurst(BulletPatternSO pattern, float extraRotationOffset)
    {
        foreach (float angle in BulletPatternMath.RadialAngles(pattern.bulletCount, pattern.spreadAngle, extraRotationOffset))
            SpawnBullet(pattern, DirFromAngle(angle));
    }

    private void FireAimedSpread(BulletPatternSO pattern)
    {
        if (player == null) return;

        Vector2 baseDir = ((Vector2)player.position - FireOrigin).normalized;
        float baseAngle = Mathf.Atan2(baseDir.y, baseDir.x) * Mathf.Rad2Deg;

        foreach (float angle in BulletPatternMath.AimedSpreadAngles(pattern.bulletCount, pattern.spreadAngle, baseAngle))
            SpawnBullet(pattern, DirFromAngle(angle));
    }

    private void FireCurtain(BulletPatternSO pattern)
    {
        int gapIndex = Random.Range(0, pattern.bulletCount);

        foreach (float angle in BulletPatternMath.CurtainAngles(pattern.bulletCount, pattern.spreadAngle, gapIndex))
            SpawnBullet(pattern, DirFromAngle(angle));
    }

    private Vector2 DirFromAngle(float angleDeg)
    {
        float rad = angleDeg * Mathf.Deg2Rad;
        return new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
    }

    private void SpawnBullet(BulletPatternSO pattern, Vector2 dir)
    {
        if (pattern.bulletPrefab == null) return;
        // prefabs kan ikke sendes over netværket, så vi sender pattern'ets nummer i listen
        int index = attackPatterns.IndexOf(pattern);
        if (IsSpawned) SpawnBulletRpc(index, FireOrigin, dir);
        else SpawnBulletLocal(index, FireOrigin, dir);
    }

    // en RPC pr. kugle, fint til små mønstre - send hele volley'en i én RPC hvis det lagger
    [Rpc(SendTo.Everyone)]
    private void SpawnBulletRpc(int index, Vector2 pos, Vector2 dir) => SpawnBulletLocal(index, pos, dir);

    private void SpawnBulletLocal(int index, Vector2 pos, Vector2 dir)
    {
        BulletPatternSO pattern = attackPatterns[index];
        GameObject go = Instantiate(pattern.bulletPrefab, pos, Quaternion.identity);
        EnemyBullet b = go.GetComponent<EnemyBullet>();
        if (b != null) b.Init(dir, pattern.bulletSpeed, pattern.damage, DisplayName);
    }

    // ---------------------------------------------------------------
    // Melee attack: contact damage on cooldown when close enough,
    // no bullets involved at all.
    // ---------------------------------------------------------------
    private IEnumerator MeleeAttackLoop()
    {
        while (true)
        {
            float jitter = Random.Range(-attackCooldownJitter, attackCooldownJitter);
            yield return new WaitForSeconds(EnemyAIMath.AttackInterval(AttackCooldown, jitter));

            if (IsDead) yield break;
            if (!RunsAI || player == null) continue;

            float distance = Vector2.Distance(transform.position, player.position);
            if (distance <= AttackRange)
            {
                // med Animator giver AttackHit() (Animation Event) skaden på slag-framet
                if (animator != null) SetTrigger("Attack");
                else player.GetComponent<ResourceController>()?.TakeDamage(stats.attackDamage, DisplayName);
            }
        }
    }

    /// <summary>
    /// Kaldes af en Animation Event på Attack-klippets slag-frame.
    /// Bliver angrebet afbrudt (Hurt/Death) når eventet aldrig, og der sker ingen skade.
    /// </summary>
    public void AttackHit()
    {
        if (!RunsAI || IsDead || player == null || stats == null) return;

        if (stats.classSo == ClassSO.Melee)
        {
            // spilleren kan være gået ud af rækkevidde under wind-up
            if (Vector2.Distance(transform.position, player.position) <= AttackRange)
                player.GetComponent<ResourceController>()?.TakeDamage(stats.attackDamage, DisplayName);
        }
        else
        {
            BulletPatternSO pattern = PickPattern();
            if (pattern != null) StartCoroutine(RunPattern(pattern));
        }
    }
}