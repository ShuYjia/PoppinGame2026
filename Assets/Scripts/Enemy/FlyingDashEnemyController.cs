using Poppin.Animation;
using UnityEngine;

/// <summary>
/// 突进型飞行敌人（与远程型 <see cref="FlyingEnemyController"/> 并列的独立敌人）：
/// 以放置位置为固定点随机巡逻，发现玩家后追击，进入突进距离后蓄力 → 高速突进撞击（一次伤害）
/// → 悬停恢复，脱战 / 玩家死亡后回巢继续巡逻。
///
/// 状态机：
/// <code>
/// Patrol ──发现玩家──▶ Chase ──进入 dashStartRange 且冷却好──▶ DashWindup ──蓄力结束──▶ Dash
///   ▲                    │                                                              │
///   │                    ├──超出 chaseRange / 玩家死亡 / 丢失视线超时──▶ Return ◀── DashRecover
///   │                    │                                                  │
///   └────────────────────┴──回到 homePosition ──▶ Patrol ◀──────────────────┘（玩家仍在追击范围则回 Chase）
/// 任意非 Dead 状态受击 ─▶ Hurt（关闭攻击窗口 + 击退 + BatIsHurt）
/// HP 归零 ─▶ Dead（关攻击、关触发器、BatDeath + 计分 + 淡出）
/// </code>
///
/// 伤害：子物体 DashHitbox 上的 <see cref="Attack"/> + CapsuleCollider2D 触发器，
/// 只在 Dash 期间同时打开（先开 Collider 再 BeginActivation），一次突进对同一玩家只结算一次。
/// 根物体上原有的 CapsuleCollider2D 触发器保留，但不挂 Attack、不参与伤害。
///
/// 与远程型的区别：本类只做突进，没有 projectilePrefab / FireProjectile / attackRange 等远程字段，
/// 两者的序列化结构完全独立，改一个不会影响另一个。
///
/// 与地面敌人的共用体系：CharacterState 管血量/无敌，LevelManager 管计分和复活重置，
/// 动画只通过 <see cref="EnemyAnimationStateMachine"/> 通知状态（Idle / Walk / Run / Attack / Hurt / Dead）。
///
/// 物理：Dynamic 刚体 + gravityScale 0 + 冻结旋转，速度驱动；与玩家实体碰撞体 IgnoreCollision 防止推挤。
/// 美术朝右绘制（Bat1.png 红眼偏右），朝向用 SpriteRenderer.flipX 镜像。
/// </summary>
[RequireComponent(typeof(Rigidbody2D))]
[RequireComponent(typeof(CharacterState))]
public class FlyingDashEnemyController : MonoBehaviour
{
    public enum FlyDashEnemyState
    {
        Patrol,
        Chase,
        DashWindup,
        Dash,
        DashRecover,
        Return,
        Hurt,
        Dead
    }

    [Header("巡逻（固定点 = 放置时的初始位置）")]
    [Tooltip("巡逻半径：以出生点为圆心的圆形区域，随机取点飞行（单位）。")]
    public float patrolRadius = 4f;
    [Tooltip("巡逻飞行速度（单位/秒）。")]
    public float patrolSpeed = 2f;
    [Tooltip("到达巡逻点后悬停多久再取下一个点（秒）。")]
    public float patrolPause = 0.8f;
    [Tooltip("单个巡逻点最长飞行时间（秒），超时换点，防止卡在墙边。")]
    public float patrolPointTimeout = 4f;
    [Tooltip("速度趋近目标速度的加速度（单位/秒²），越小越飘。")]
    public float steerAcceleration = 10f;
    [Tooltip("出生时朝右（true）还是朝左（false）。")]
    public bool startFacingRight = true;

    [Header("发现玩家")]
    [Tooltip("面朝方向的扇形检测半径（单位）。")]
    public float sightRange = 6f;
    [Tooltip("扇形总角度（度）。120 = 正前方左右各 60 度。")]
    [Range(1f, 360f)]
    public float sightAngle = 120f;
    [Tooltip("身后多近也算发现（全向小圆，单位）：防止玩家贴脸贴背时看不见。")]
    public float backSenseRange = 1.5f;
    [Tooltip("遮挡视线的层（不要勾 Player / Enemy）。")]
    public LayerMask obstacleMask = ~((1 << 6) | (1 << 7));
    [Tooltip("丢失视线后还会继续追多久（秒）。")]
    public float loseTargetTime = 2f;
    [Tooltip("视线检测瞄准点相对玩家脚底的偏移（默认瞄身体中心）。")]
    public Vector2 aimOffset = new Vector2(0f, 1.1f);

    [Header("追击")]
    [Tooltip("追击速度（单位/秒）。")]
    public float chaseSpeed = 3.5f;
    [Tooltip("追击范围（单位）：以敌人自身为圆心，玩家超出即脱战。")]
    public float chaseRange = 9f;

    [Header("突进攻击")]
    [Tooltip("进入该距离且当前能看见玩家时开始蓄力（单位）。")]
    public float dashStartRange = 3f;
    [Tooltip("蓄力悬停时长（秒），给玩家反应时间。")]
    public float dashWindup = 0.15f;
    [Tooltip("突进速度（单位/秒）。")]
    public float dashSpeed = 14f;
    [Tooltip("单次突进最长持续时间（秒）。")]
    public float dashDuration = 0.35f;
    [Tooltip("突进冷却（秒），从突进开始时计算。")]
    public float dashCooldown = 1.5f;
    [Tooltip("突进结束后的悬停恢复时长（秒）。")]
    public float dashRecoverTime = 0.25f;
    [Tooltip("突进撞击伤害；Awake 时写入 dashAttack.damage，运行时以 dashAttack.damage 结算。")]
    public float dashDamage = 10f;
    [Tooltip("突进攻击组件（子物体 DashHitbox 上的 Attack）：只在 Dash 期间启用。")]
    public Attack dashAttack;
    [Tooltip("突进伤害碰撞体（子物体 DashHitbox 上的 CapsuleCollider2D 触发器）：只在 Dash 期间启用。")]
    public Collider2D dashHitboxCollider;

    [Header("受击")]
    [Tooltip("被打时的击退速度（单位/秒）。")]
    public float knockbackSpeed = 4f;
    [Tooltip("受击硬直时长（秒）。")]
    public float hurtStun = 0.3f;

    [Header("死亡")]
    [Tooltip("死亡动画播完后淡出的时长（秒）。BatDeath 约 0.7 秒。")]
    public float deathFadeTime = 0.8f;
    [Tooltip("击杀基础分。")]
    public int killScore = 50;

    [Header("表现")]
    [Tooltip("美术是否朝右绘制。Bat1.png 朝右，保持 true。")]
    public bool spriteFacesRight = true;
    [Tooltip("悬停时的上下浮动幅度（单位/秒）。0 = 完全静止。")]
    public float hoverAmplitude = 0.12f;
    [Tooltip("悬停浮动的频率（弧度/秒）。")]
    public float hoverFrequency = 2.5f;

    public FlyDashEnemyState State { get; private set; } = FlyDashEnemyState.Patrol;

    /// <summary>1 朝右，-1 朝左。</summary>
    public int Facing { get; private set; } = 1;

    /// <summary>当前突进方向（只有 Dash 期间有意义，蓄力结束时锁定一次）。</summary>
    public Vector2 DashDirection => dashDirection;

    protected Rigidbody2D rb;
    protected CharacterState stats;
    protected SpriteRenderer spriteRenderer;
    protected EnemyAnimationStateMachine animFsm;

    private Transform player;
    private CharacterState playerStats;
    private Collider2D[] ownColliders;
    private Vector2 homePosition;
    private Vector2 patrolTarget;
    private Vector2 lastKnownPlayerPosition;

    /// <summary>蓄力结束时锁定的突进方向，Dash 期间不再修正。</summary>
    private Vector2 dashDirection;

    private float lastSeenTime = -999f;
    private float pauseTimer;
    private float pointTimer;
    private float stateTimer;
    private float nextDashTime;
    private float hoverPhase;
    private bool playerCollisionIgnored;
    private Color baseColor = Color.white;

    private void Awake()
    {
        rb = GetComponent<Rigidbody2D>();
        stats = GetComponent<CharacterState>();
        spriteRenderer = GetComponent<SpriteRenderer>();
        animFsm = GetComponent<EnemyAnimationStateMachine>();
        ownColliders = GetComponents<Collider2D>();

        rb.bodyType = RigidbodyType2D.Dynamic;
        rb.gravityScale = 0f;
        rb.freezeRotation = true;
        rb.interpolation = RigidbodyInterpolation2D.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode2D.Continuous;

        if (spriteRenderer != null)
            baseColor = spriteRenderer.color;

        ResolveDashHitbox();

        // 伤害数字只有一个权威出口：控制器的 dashDamage 写进 Attack，结算只看 Attack.damage。
        // 同时保证突进开始前攻击窗口是关闭的（预制体里本来就是关闭的，这里做运行时兜底）。
        if (dashAttack != null)
        {
            dashAttack.owner = transform;
            dashAttack.damage = dashDamage;
            dashAttack.hitOncePerActivation = true;
        }
        CloseAttackWindow();
    }

    /// <summary>
    /// 解析子物体 DashHitbox 上的 Attack 与触发器。根物体上本来也有一个 CapsuleCollider2D，
    /// 所以不能用 GetComponentInChildren（包含自身会取到根的那个），必须按子物体名找。
    /// </summary>
    private void ResolveDashHitbox()
    {
        if (dashAttack == null)
        {
            Transform hitbox = transform.Find("DashHitbox");
            if (hitbox != null)
                dashAttack = hitbox.GetComponent<Attack>();
        }

        if (dashHitboxCollider == null && dashAttack != null)
            dashHitboxCollider = dashAttack.GetComponent<Collider2D>();

#if UNITY_EDITOR
        if (dashHitboxCollider != null && dashHitboxCollider.gameObject == gameObject)
            Debug.LogError("[FlyingDashEnemy] dashHitboxCollider 指向了根物体上的触发器，" +
                           "突进窗口会变成常驻伤害，请检查 DashHitbox 子物体。", this);
#endif
    }

    private void OnEnable()
    {
        if (stats == null)
            return;

        stats.OnTakeDamage.AddListener(OnHurt);
        stats.Died += OnDied;
    }

    private void OnDisable()
    {
        if (stats == null)
            return;

        stats.OnTakeDamage.RemoveListener(OnHurt);
        stats.Died -= OnDied;
    }

    private void Start()
    {
        homePosition = rb.position;
        patrolTarget = homePosition;
        lastKnownPlayerPosition = homePosition;
        hoverPhase = Random.Range(0f, Mathf.PI * 2f);
        SetFacing(startFacingRight ? 1 : -1);
        ResolvePlayer();
        nextDashTime = 0f;
        EnterPatrol();

        if (LevelManager.Instance != null)
            LevelManager.Instance.PlayerRespawned += ResetToHome;
    }

    private void OnDestroy()
    {
        if (LevelManager.Instance != null)
            LevelManager.Instance.PlayerRespawned -= ResetToHome;
    }

    // ───────────────────────────── 状态机 ─────────────────────────────

    private void FixedUpdate()
    {
        if (player == null)
            ResolvePlayer();

        float dt = Time.fixedDeltaTime;
        bool sees = CanSeePlayer();
        if (sees)
        {
            lastSeenTime = Time.time;
            lastKnownPlayerPosition = player.position;
        }

        switch (State)
        {
            case FlyDashEnemyState.Patrol:
                TickPatrol(dt, sees);
                break;
            case FlyDashEnemyState.Chase:
                TickChase(dt, sees);
                break;
            case FlyDashEnemyState.DashWindup:
                TickDashWindup(dt);
                break;
            case FlyDashEnemyState.Dash:
                TickDash(dt);
                break;
            case FlyDashEnemyState.DashRecover:
                TickDashRecover(dt);
                break;
            case FlyDashEnemyState.Return:
                TickReturn(dt, sees);
                break;
            case FlyDashEnemyState.Hurt:
                TickHurt(dt);
                break;
            case FlyDashEnemyState.Dead:
                // 死亡后不再主动移动（速度在 OnDied 里清零）。
                break;
        }
    }

    private void TickPatrol(float dt, bool sees)
    {
        if (sees)
        {
            EnterChase();
            return;
        }

        // 被击飞 / 追丢后离固定点太远：先回巢，别在半路上继续随机取点。
        if (Vector2.Distance(rb.position, homePosition) > patrolRadius * 1.5f)
        {
            EnterReturn();
            return;
        }

        if (pauseTimer > 0f)
        {
            pauseTimer -= dt;
            Steer(HoverVelocity(), dt);
            return;
        }

        pointTimer -= dt;
        Vector2 delta = patrolTarget - rb.position;
        if (delta.magnitude <= arriveDistance() || pointTimer <= 0f)
        {
            pauseTimer = patrolPause;
            PickPatrolTarget();
            return;
        }

        if (Mathf.Abs(delta.x) > 0.05f)
            SetFacing(delta.x > 0f ? 1 : -1);

        Steer(delta.normalized * patrolSpeed, dt);
        PlayAnimation(EnemyAnimationState.Walk);
    }

    private void TickChase(float dt, bool sees)
    {
        if (player == null || playerStats == null || playerStats.IsDead)
        {
            EnterReturn();
            return;
        }

        float distance = Vector2.Distance(rb.position, player.position);
        if (distance > chaseRange || (!sees && Time.time - lastSeenTime > loseTargetTime))
        {
            EnterReturn();
            return;
        }

        Vector2 target = sees ? (Vector2)player.position : lastKnownPlayerPosition;
        FaceTowards(target);

        // 起手要求此刻真的看得见玩家：避免对着墙后的「最后已知点」突进。
        if (sees && distance <= dashStartRange && Time.time >= nextDashTime)
        {
            EnterDashWindup();
            return;
        }

        Vector2 delta = target - rb.position;
        if (delta.sqrMagnitude > 0.0001f)
            Steer(delta.normalized * chaseSpeed, dt);
        else
            Steer(HoverVelocity(), dt);

        PlayAnimation(EnemyAnimationState.Run);
    }

    private void TickDashWindup(float dt)
    {
        if (player == null || playerStats == null || playerStats.IsDead)
        {
            EnterReturn();
            return;
        }

        if (Vector2.Distance(rb.position, player.position) > chaseRange)
        {
            EnterReturn();
            return;
        }

        // 蓄力期间持续对准玩家（真正的方向在蓄力结束那一刻才锁定）。
        FaceTowards(player.position);
        Steer(HoverVelocity(), dt);

        stateTimer -= dt;
        if (stateTimer > 0f)
            return;

        EnterDash();
    }

    private void TickDash(float dt)
    {
        // 方向锁定后不再修正，也不再被 steerAcceleration 拉回。
        rb.velocity = dashDirection * Mathf.Max(0f, dashSpeed);

        stateTimer -= dt;
        if (stateTimer <= 0f)
            EnterDashRecover();
    }

    private void TickDashRecover(float dt)
    {
        Steer(HoverVelocity(), dt);

        stateTimer -= dt;
        if (stateTimer > 0f)
            return;

        bool stillInChase = player != null && playerStats != null && !playerStats.IsDead
                            && Vector2.Distance(rb.position, player.position) <= chaseRange;

        if (stillInChase)
            EnterChase();
        else
            EnterReturn();
    }

    private void TickReturn(float dt, bool sees)
    {
        if (sees && player != null && playerStats != null && !playerStats.IsDead)
        {
            EnterChase();
            return;
        }

        if (Vector2.Distance(rb.position, homePosition) <= arriveDistance())
        {
            EnterPatrol();
            return;
        }

        Vector2 delta = homePosition - rb.position;
        if (Mathf.Abs(delta.x) > 0.05f)
            SetFacing(delta.x > 0f ? 1 : -1);

        Steer(delta.normalized * patrolSpeed, dt);
        PlayAnimation(EnemyAnimationState.Walk);
    }

    private void TickHurt(float dt)
    {
        // 击退冲量自然衰减；飞行敌人没有地面可撞，也不用检查崖边。
        rb.velocity = Vector2.MoveTowards(rb.velocity, Vector2.zero, 12f * dt);
        stateTimer -= dt;
        if (stateTimer > 0f)
            return;

        if (player != null && playerStats != null && !playerStats.IsDead
            && Time.time - lastSeenTime < loseTargetTime)
            EnterChase();
        else
            EnterReturn();
    }

    private void EnterPatrol()
    {
        State = FlyDashEnemyState.Patrol;
        pauseTimer = 0f;
        pointTimer = patrolPointTimeout;
        stateTimer = 0f;
        CloseAttackWindow();
        PickPatrolTarget();
        PlayAnimation(EnemyAnimationState.Walk);
    }

    private void EnterChase()
    {
        State = FlyDashEnemyState.Chase;
        stateTimer = 0f;
        CloseAttackWindow();

        if (player != null)
        {
            lastKnownPlayerPosition = player.position;
            FaceTowards(player.position);
        }

        PlayAnimation(EnemyAnimationState.Run);
    }

    private void EnterDashWindup()
    {
        State = FlyDashEnemyState.DashWindup;
        stateTimer = Mathf.Max(0f, dashWindup);

        if (player != null)
        {
            lastKnownPlayerPosition = player.position;
            FaceTowards(player.position);
        }

        PlayAnimation(EnemyAnimationState.Attack, true);
    }

    private void EnterDash()
    {
        State = FlyDashEnemyState.Dash;

        // 方向只用「蓄力结束时记录的位置」算一次：看得见玩家时 FixedUpdate 已把最近位置刷进
        // lastKnownPlayerPosition，看不见时用的就是最后一次见到的点。
        Vector2 origin = rb.position;
        Vector2 aim = lastKnownPlayerPosition;
        Vector2 raw = aim - origin;
        dashDirection = raw.sqrMagnitude > 0.0001f ? raw.normalized : new Vector2(Facing, 0f);
        if (Mathf.Abs(dashDirection.x) > 0.05f)
            SetFacing(dashDirection.x > 0f ? 1 : -1);

        stateTimer = Mathf.Max(0f, dashDuration);
        nextDashTime = Time.time + Mathf.Max(0f, dashCooldown);

        // 开关顺序：先让碰撞体进物理世界，再启用 Attack（清命中记录）。
        // 玩家此刻已经站在命中盒里也不会漏：没有 Enter 还有每个物理步的 OnTriggerStay2D。
        if (dashHitboxCollider != null)
            dashHitboxCollider.enabled = true;
        if (dashAttack != null)
            dashAttack.BeginActivation();

        PlayAnimation(EnemyAnimationState.Attack);
        rb.velocity = dashDirection * Mathf.Max(0f, dashSpeed);
    }

    private void EnterDashRecover()
    {
        State = FlyDashEnemyState.DashRecover;
        stateTimer = Mathf.Max(0f, dashRecoverTime);
        CloseAttackWindow();
        rb.velocity = Vector2.zero;
        PlayAnimation(EnemyAnimationState.Idle);
    }

    private void EnterReturn()
    {
        State = FlyDashEnemyState.Return;
        stateTimer = 0f;
        CloseAttackWindow();
        PlayAnimation(EnemyAnimationState.Walk);
    }

    /// <summary>关闭突进攻击窗口（先清记录并禁用 Attack，再关命中盒碰撞体）。幂等，可在任何状态入口调用。</summary>
    private void CloseAttackWindow()
    {
        if (dashAttack != null)
            dashAttack.EndActivation();

        if (dashHitboxCollider != null && dashHitboxCollider.enabled)
            dashHitboxCollider.enabled = false;
    }

    private void PickPatrolTarget()
    {
        pointTimer = patrolPointTimeout;
        for (int i = 0; i < 8; i++)
        {
            Vector2 candidate = homePosition + Random.insideUnitCircle * patrolRadius;
            if (!SegmentBlocked(rb.position, candidate))
            {
                patrolTarget = candidate;
                return;
            }
        }

        // 全被挡住时至少往 home 靠，不会原地卡死。
        patrolTarget = homePosition;
    }

    private float arriveDistance()
    {
        return Mathf.Max(0.2f, patrolRadius * 0.08f);
    }

    // ───────────────────────────── 受击 / 死亡 ─────────────────────────────

    private void OnHurt(Transform attacker)
    {
        if (State == FlyDashEnemyState.Dead || stats == null)
            return;

        // 打断突进：先关攻击窗口，否则触发器会带着 enabled 继续每物理步结算。
        CloseAttackWindow();

        Vector2 away = Facing > 0 ? Vector2.left : Vector2.right;
        if (attacker != null)
        {
            Vector2 delta = rb.position - (Vector2)attacker.position;
            if (delta.sqrMagnitude > 0.0001f)
                away = delta.normalized;
        }

        if (player != null)
            lastKnownPlayerPosition = player.position;
        lastSeenTime = Time.time;
        State = FlyDashEnemyState.Hurt;
        stateTimer = Mathf.Max(0f, hurtStun);
        dashDirection = Vector2.zero;
        rb.velocity = away * Mathf.Max(0f, knockbackSpeed);
        PlayAnimation(EnemyAnimationState.Hurt, true);
    }

    private void OnDied()
    {
        if (State == FlyDashEnemyState.Dead)
            return;

        State = FlyDashEnemyState.Dead;
        rb.velocity = Vector2.zero;
        stateTimer = 0f;
        dashDirection = Vector2.zero;

        foreach (Attack attack in GetComponentsInChildren<Attack>(true))
        {
            attack.EndActivation();
            attack.enabled = false;
        }

        foreach (Collider2D collider in ownColliders)
        {
            if (collider != null && collider.isTrigger)
                collider.enabled = false;
        }

        // ownColliders 只含根物体上的碰撞体，子物体的命中盒要单独关。
        if (dashHitboxCollider != null)
            dashHitboxCollider.enabled = false;

        PlayAnimation(EnemyAnimationState.Dead, true);

        if (LevelManager.Instance != null)
            LevelManager.Instance.RegisterKill(killScore);

        StartCoroutine(FadeOutAndHide());
    }

    private System.Collections.IEnumerator FadeOutAndHide()
    {
        float timer = 0f;
        while (timer < deathFadeTime)
        {
            timer += Time.deltaTime;
            if (spriteRenderer != null)
            {
                Color color = baseColor;
                color.a = Mathf.Lerp(1f, 0f, Mathf.Clamp01(timer / Mathf.Max(0.01f, deathFadeTime)));
                spriteRenderer.color = color;
            }
            yield return null;
        }

        gameObject.SetActive(false);
    }

    /// <summary>玩家复活时：飞回出生点、回满血、重新巡逻。已死亡的敌人不复活。</summary>
    public void ResetToHome()
    {
        if (State == FlyDashEnemyState.Dead || !isActiveAndEnabled || stats == null)
            return;

        CloseAttackWindow();
        rb.velocity = Vector2.zero;
        rb.position = homePosition;
        transform.position = homePosition;
        stats.ResetToFull();
        stats.ClearInvincibility();
        if (spriteRenderer != null)
            spriteRenderer.color = baseColor;
        lastSeenTime = -999f;
        lastKnownPlayerPosition = homePosition;
        dashDirection = Vector2.zero;
        nextDashTime = 0f;
        SetFacing(startFacingRight ? 1 : -1);
        EnterPatrol();
    }

    // ───────────────────────────── 感知 / 运动 ─────────────────────────────

    private bool CanSeePlayer()
    {
        if (player == null || playerStats == null || State == FlyDashEnemyState.Dead || playerStats.IsDead)
            return false;

        Vector2 me = rb.position;
        Vector2 toTarget = (Vector2)player.position - me;
        float distance = toTarget.magnitude;
        if (distance > sightRange)
            return false;

        // 只有「还没盯上玩家」的状态看朝向扇形；追击 / 蓄力 / 突进 / 恢复 / 受击都不看。
        bool coneLimited = State == FlyDashEnemyState.Patrol || State == FlyDashEnemyState.Return;
        if (coneLimited && distance > backSenseRange)
        {
            Vector2 facing = Facing > 0 ? Vector2.right : Vector2.left;
            float cosLimit = Mathf.Cos(sightAngle * 0.5f * Mathf.Deg2Rad);
            if (Vector2.Dot(toTarget.normalized, facing) < cosLimit)
                return false;
        }

        return !SegmentBlocked(me, (Vector2)player.position + aimOffset);
    }

    private bool SegmentBlocked(Vector2 from, Vector2 to)
    {
        if (from == to)
            return false;

        RaycastHit2D[] hits = Physics2D.LinecastAll(from, to, obstacleMask);
        for (int i = 0; i < hits.Length; i++)
        {
            Collider2D hit = hits[i].collider;
            if (hit == null)
                continue;
            if (hit.transform == transform || hit.transform.IsChildOf(transform))
                continue;
            return true;
        }
        return false;
    }

    private void Steer(Vector2 desiredVelocity, float dt)
    {
        rb.velocity = Vector2.MoveTowards(rb.velocity, desiredVelocity,
            Mathf.Max(0f, steerAcceleration) * dt);
    }

    private Vector2 HoverVelocity()
    {
        return new Vector2(0f, Mathf.Sin(Time.time * hoverFrequency + hoverPhase) * hoverAmplitude);
    }

    private void ResolvePlayer()
    {
        PlayerController controller = FindObjectOfType<PlayerController>();
        if (controller == null)
            return;

        player = controller.transform;
        playerStats = controller.GetComponent<CharacterState>();
        IgnorePlayerCollision(controller);
    }

    private void IgnorePlayerCollision(PlayerController controller)
    {
        if (playerCollisionIgnored || controller == null || ownColliders == null)
            return;

        Collider2D[] playerColliders = controller.GetComponentsInChildren<Collider2D>();
        foreach (Collider2D mine in ownColliders)
        {
            if (mine == null || mine.isTrigger)
                continue;
            foreach (Collider2D theirs in playerColliders)
            {
                if (theirs != null)
                    Physics2D.IgnoreCollision(mine, theirs, true);
            }
        }

        playerCollisionIgnored = true;
    }

    private void SetFacing(int direction)
    {
        Facing = direction >= 0 ? 1 : -1;
        if (spriteRenderer != null)
            spriteRenderer.flipX = spriteFacesRight ? Facing < 0 : Facing > 0;
    }

    /// <summary>按目标点的水平方向转向（x 差太小就不转身，避免抖动）。</summary>
    private void FaceTowards(Vector2 target)
    {
        float dx = target.x - rb.position.x;
        if (Mathf.Abs(dx) > 0.05f)
            SetFacing(dx > 0f ? 1 : -1);
    }

    /// <summary>行为层只通知动画状态；播哪一段、要不要重播由动画 FSM 的绑定表决定。</summary>
    protected void PlayAnimation(EnemyAnimationState state, bool restart = false)
    {
        if (animFsm != null)
            animFsm.ChangeState(state, restart);
    }

    // ───────────────────────────── Scene 面板可视化 ─────────────────────────────

    private void OnDrawGizmosSelected()
    {
        Vector2 center = Application.isPlaying && rb != null ? rb.position : (Vector2)transform.position;
        Vector2 home = Application.isPlaying ? homePosition : center;
        int facingSign = (Application.isPlaying ? Facing : (startFacingRight ? 1 : -1)) >= 0 ? 1 : -1;
        Vector2 facing = facingSign > 0 ? Vector2.right : Vector2.left;

        // 巡逻范围（以固定点为圆心）+ 固定点十字。
        DrawCircle(home, patrolRadius, new Color(1f, 0.85f, 0.2f, 0.9f));
        Gizmos.color = new Color(1f, 0.85f, 0.2f, 1f);
        Gizmos.DrawLine(home + Vector2.left * 0.2f, home + Vector2.right * 0.2f);
        Gizmos.DrawLine(home + Vector2.down * 0.2f, home + Vector2.up * 0.2f);

        // 追击范围 / 突进起始范围 / 背后贴脸检测。
        DrawCircle(center, chaseRange, new Color(1f, 0.55f, 0.1f, 0.75f));
        DrawCircle(center, dashStartRange, new Color(0.9f, 0.2f, 0.8f, 0.9f));
        DrawCircle(center, backSenseRange, new Color(1f, 0.3f, 0.3f, 0.4f));

        // 视野扇形 + 朝向线。
        DrawSector(center, facing, sightRange, sightAngle, new Color(1f, 0.25f, 0.25f, 0.9f));
        Gizmos.color = new Color(0.2f, 0.9f, 1f, 1f);
        Gizmos.DrawLine(center, center + facing * 1.2f);

        // 运行期：视线检测线（黄 = 看得到，灰 = 被挡 / 不可见）。
        if (Application.isPlaying && player != null)
        {
            Gizmos.color = CanSeePlayer() ? new Color(1f, 0.9f, 0.2f, 0.8f) : new Color(0.6f, 0.6f, 0.6f, 0.5f);
            Gizmos.DrawLine(center, (Vector2)player.position + aimOffset);
        }

        // 突进命中盒：与子物体同矩阵；Dash 中红色，其余时间灰色。
        if (dashHitboxCollider != null)
        {
            CapsuleCollider2D capsule = dashHitboxCollider as CapsuleCollider2D;
            Gizmos.matrix = dashHitboxCollider.transform.localToWorldMatrix;
            Gizmos.color = dashHitboxCollider.enabled
                ? new Color(1f, 0.15f, 0.15f, 1f)
                : new Color(0.6f, 0.6f, 0.6f, 0.5f);
            if (capsule != null)
                Gizmos.DrawWireCube(capsule.offset, capsule.size);
            else
                Gizmos.DrawWireSphere(dashHitboxCollider.offset, 0.4f);
            Gizmos.matrix = Matrix4x4.identity;
        }

        // 突进包络：Dash 中画真实方向与距离，其余时间画朝向的预览。
        Vector2 envelope = Application.isPlaying && State == FlyDashEnemyState.Dash
            ? dashDirection * dashSpeed * dashDuration
            : facing * dashSpeed * dashDuration * 0.35f;
        Gizmos.color = new Color(0.9f, 0.2f, 0.8f, 0.9f);
        Gizmos.DrawLine(center, center + envelope);
    }

    private static void DrawCircle(Vector2 center, float radius, Color color)
    {
        if (radius <= 0f)
            return;

        Gizmos.color = color;
        const int segments = 48;
        Vector2 previous = center + new Vector2(radius, 0f);
        for (int i = 1; i <= segments; i++)
        {
            float angle = i * Mathf.PI * 2f / segments;
            Vector2 next = center + new Vector2(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius);
            Gizmos.DrawLine(previous, next);
            previous = next;
        }
    }

    private static void DrawSector(Vector2 center, Vector2 facing, float radius, float totalAngle, Color color)
    {
        if (radius <= 0f)
            return;

        Gizmos.color = color;
        float baseAngle = Mathf.Atan2(facing.y, facing.x);
        float half = totalAngle * 0.5f * Mathf.Deg2Rad;
        const int segments = 24;
        Vector2 previous = center + new Vector2(Mathf.Cos(baseAngle - half), Mathf.Sin(baseAngle - half)) * radius;
        Gizmos.DrawLine(center, previous);
        for (int i = 1; i <= segments; i++)
        {
            float angle = baseAngle - half + (2f * half * i / segments);
            Vector2 next = center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
            Gizmos.DrawLine(previous, next);
            previous = next;
        }
        Gizmos.DrawLine(previous, center);
    }
}
