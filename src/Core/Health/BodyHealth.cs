namespace Automs.Core.Health;

/// <summary>How something hurts: decides whether a lost part is crushed, cut off or burnt, and what bleeds.</summary>
public enum DamageKind : byte { Blunt, Crush, Cut, Burn, Suffocate }

/// <summary>What has become of a body part.</summary>
public enum PartState : byte
{
    /// <summary>Whole (perhaps bruised: health below full, heals by itself).</summary>
    Fine,
    /// <summary>Broken bone: works badly until it mends (slowly).</summary>
    Broken,
    /// <summary>Crushed flat: useless until respawn.</summary>
    Crushed,
    /// <summary>Cut off: gone until respawn.</summary>
    Severed,
    /// <summary>Burnt away: useless until respawn.</summary>
    Burnt,
}

/// <summary>
/// A living body's damage, part by part: health, broken bones, lost limbs, bleeding and blood.
/// Any <see cref="BodyPlan"/> (players and creatures alike). Server side; clients get
/// <see cref="Encode"/>d snapshots.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A part at zero health is lost: crushed, severed or burnt by what did it, and so is
/// everything hanging from it. Losing a vital part (head, torso) kills.</item>
/// <item>A bone breaks when a single blunt or crushing blow takes more than half the part's health,
/// or when it drops under a third. A broken bone mends in <see cref="MendTime"/>.</item>
/// <item>Cuts, lost parts and broken bones from big blows bleed; bleeding slows as it clots.
/// Below <see cref="FaintBlood"/> of the plan's blood the body dies.</item>
/// <item>Bruises heal while the blood is up; lost parts stay lost until respawn.</item>
/// </list>
/// </remarks>
public sealed class BodyHealth
{
    /// <summary>Seconds for a broken bone to mend.</summary>
    public const float MendTime = 180f;

    /// <summary>Health points a second a whole part gets back (while not bleeding much).</summary>
    public const float HealRate = 0.25f;

    /// <summary>The fraction of its blood a body dies under.</summary>
    public const float FaintBlood = 0.4f;

    /// <summary>Litres a second a lost limb bleeds at first (it clots over half a minute or so).</summary>
    private const float StumpBleed = 0.04f;

    private const float ClotTime = 30f;

    private readonly float[] _health;
    private readonly PartState[] _state;
    private readonly float[] _mend;

    public BodyHealth(BodyPlan plan)
    {
        Plan = plan;
        _health = plan.Parts.Select(p => p.MaxHealth).ToArray();
        _state = new PartState[plan.Parts.Count];
        _mend = new float[plan.Parts.Count];
        Blood = plan.Blood;
    }

    public BodyPlan Plan { get; }

    /// <summary>Litres of blood left.</summary>
    public float Blood { get; private set; }

    /// <summary>Litres a second being lost.</summary>
    public float Bleeding { get; private set; }

    public bool IsDead { get; private set; }

    /// <summary>What killed it, once dead.</summary>
    public DamageKind? CauseOfDeath { get; private set; }

    /// <summary>Counts every change, so a sender knows when to send a snapshot.</summary>
    public int Version { get; private set; }

    public float Health(int part) => _health[part];
    public PartState State(int part) => _state[part];
    public bool Lost(int part) => _state[part] is PartState.Crushed or PartState.Severed or PartState.Burnt;
    public bool Broken(int part) => _state[part] == PartState.Broken;

    /// <summary>
    /// Hurts one part. Returns the parts lost by it (the part, and what hung from it), for the
    /// game to show (a limb flying off, a squashed one).
    /// </summary>
    public IReadOnlyList<int> Hurt(int part, float damage, DamageKind kind)
    {
        if (IsDead || damage <= 0 || part < 0 || Lost(part))
            return [];
        var p = Plan.Parts[part];
        var lost = new List<int>();
        var heavy = damage > p.MaxHealth * 0.5f;
        _health[part] = Math.Max(0, _health[part] - damage);
        if (_health[part] <= 0)
        {
            Lose(part, kind switch { DamageKind.Cut => PartState.Severed, DamageKind.Burn => PartState.Burnt, _ => PartState.Crushed }, lost);
            if (kind != DamageKind.Burn)
                Bleeding += StumpBleed;
        }
        else if (_state[part] == PartState.Fine && p.Role != PartRole.Head
                 && (kind is DamageKind.Blunt or DamageKind.Crush && heavy || _health[part] < p.MaxHealth / 3))
        {
            _state[part] = PartState.Broken;
            _mend[part] = MendTime;
            if (heavy)
                Bleeding += 0.01f; // an open break
        }
        if (kind == DamageKind.Cut)
            Bleeding += damage * 0.0005f;
        if (lost.Any(i => Plan.Parts[i].Vital) || p.Vital && _health[part] <= 0)
            Die(kind);
        Version++;
        return lost;
    }

    /// <summary>
    /// Spreads a blow over the parts by weight (part index → share). Returns what was lost.
    /// </summary>
    public IReadOnlyList<int> HurtSpread(float damage, DamageKind kind, IEnumerable<(int Part, float Share)> shares)
    {
        var lost = new List<int>();
        foreach (var (part, share) in shares)
            lost.AddRange(Hurt(part, damage * share, kind));
        return lost;
    }

    /// <summary>
    /// A fall of <paramref name="drop"/> metres onto something hard, feet first: nothing under
    /// 3.5 m (as in Minecraft, three blocks are safe), then the legs take it, and from higher the
    /// torso. About 10 m breaks a shin, 23 m kills.
    /// </summary>
    public IReadOnlyList<int> Fall(float drop)
    {
        if (drop <= 3.5f)
            return [];
        var damage = 12f * (drop - 3.5f);
        return HurtSpread(damage, DamageKind.Blunt, RoleShares(
            (PartRole.Leg, 0.6f, lowerFirst: true), (PartRole.Torso, 0.35f, lowerFirst: true), (PartRole.Head, 0.05f, false)));
    }

    /// <summary>
    /// Pinned under or struck by something heavy: <paramref name="damage"/> spread over the parts
    /// it reaches (a height range, fractions of the body's height).
    /// </summary>
    public IReadOnlyList<int> Crush(float damage, float bottom, float top)
    {
        var parts = new List<(int, float)>();
        for (var i = 0; i < Plan.Parts.Count; i++)
        {
            var p = Plan.Parts[i];
            var overlap = Math.Min(top, p.Top) - Math.Max(bottom, p.Bottom);
            if (overlap > 0 && !Lost(i))
                parts.Add((i, overlap / (p.Top - p.Bottom)));
        }
        var total = parts.Sum(x => x.Item2);
        return total <= 0 ? [] : HurtSpread(damage, DamageKind.Crush, parts.Select(x => (x.Item1, x.Item2 / total)));
    }

    /// <summary>Lava, fire: every part a little, the legs most (they're in it first).</summary>
    public IReadOnlyList<int> Burn(float damage, float depth)
    {
        var lost = new List<int>();
        for (var i = 0; i < Plan.Parts.Count; i++)
        {
            var p = Plan.Parts[i];
            if (p.Bottom < depth)
                lost.AddRange(Hurt(i, damage, DamageKind.Burn));
        }
        return lost;
    }

    /// <summary>Out of air (drowning): the chest takes it.</summary>
    public void Suffocate(float damage)
    {
        var chest = Enumerable.Range(0, Plan.Parts.Count).FirstOrDefault(i => Plan.Parts[i].Role == PartRole.Torso && Plan.Parts[i].Vital);
        Hurt(chest, damage, DamageKind.Suffocate);
    }

    /// <summary>Time passing: bleeding, clotting, healing and mending.</summary>
    public void Tick(float dt)
    {
        if (IsDead)
            return;
        var changed = false;
        if (Bleeding > 0)
        {
            Blood = Math.Max(0, Blood - Bleeding * dt);
            Bleeding *= MathF.Exp(-dt / ClotTime);
            if (Bleeding < 0.0005f)
                Bleeding = 0;
            changed = true;
            if (Blood < Plan.Blood * FaintBlood)
            {
                Die(DamageKind.Cut);
                return;
            }
        }
        else if (Blood < Plan.Blood)
        {
            Blood = Math.Min(Plan.Blood, Blood + Plan.Blood * 0.002f * dt);
            changed = true;
        }
        var healing = Bleeding < 0.01f && Blood > Plan.Blood * 0.7f;
        for (var i = 0; i < _health.Length; i++)
        {
            if (Lost(i))
                continue;
            if (_state[i] == PartState.Broken && (_mend[i] -= dt) <= 0)
            {
                _state[i] = PartState.Fine;
                changed = true;
            }
            var max = Plan.Parts[i].MaxHealth;
            if (healing && _health[i] < max)
            {
                // A broken bone's part heals no further than the break allows until it mends.
                var cap = _state[i] == PartState.Broken ? max * 0.5f : max;
                if (_health[i] < cap)
                {
                    _health[i] = Math.Min(cap, _health[i] + HealRate * dt);
                    changed = true;
                }
            }
        }
        if (changed)
            Version++;
    }

    /// <summary>Whole again (respawn).</summary>
    public void Restore()
    {
        for (var i = 0; i < _health.Length; i++)
        {
            _health[i] = Plan.Parts[i].MaxHealth;
            _state[i] = PartState.Fine;
            _mend[i] = 0;
        }
        Blood = Plan.Blood;
        Bleeding = 0;
        IsDead = false;
        CauseOfDeath = null;
        Version++;
    }

    // ---------------------------------------------------------------- what it can still do

    /// <summary>How much of its walking speed is left (0.15 crawling on no legs … 1).</summary>
    public float MoveScale
    {
        get
        {
            var scale = 1f;
            foreach (var (part, i) in Plan.Parts.Select((p, i) => (p, i)))
            {
                if (part.Role == PartRole.Leg)
                    scale *= Lost(i) ? 0.45f : Broken(i) ? 0.7f : 1f;
                else if (part.Role == PartRole.Torso && Broken(i))
                    scale *= 0.6f;
            }
            return Math.Max(0.15f, scale);
        }
    }

    /// <summary>Whether it can sprint: no leg broken or lost.</summary>
    public bool CanSprint => !LegsHurt;

    /// <summary>How high it can still jump (0 with a leg gone, half with one broken).</summary>
    public float JumpScale
    {
        get
        {
            var scale = 1f;
            for (var i = 0; i < Plan.Parts.Count; i++)
                if (Plan.Parts[i].Role == PartRole.Leg)
                    scale = Math.Min(scale, Lost(i) ? 0f : Broken(i) ? 0.5f : 1f);
            return scale;
        }
    }

    /// <summary>
    /// How fast it can work with its hands (mining, chopping): the better arm's; a broken arm
    /// works at half, a lost one not at all; with no arm left, a little (feet, teeth).
    /// </summary>
    public float WorkScale
    {
        get
        {
            float left = 1f, right = 1f;
            for (var i = 0; i < Plan.Parts.Count; i++)
            {
                var p = Plan.Parts[i];
                if (p.Role != PartRole.Arm)
                    continue;
                var arm = Lost(i) ? 0f : Broken(i) ? 0.5f : 1f;
                if (p.Side < 0)
                    left = Math.Min(left, arm);
                else
                    right = Math.Min(right, arm);
            }
            var hasArms = Plan.Parts.Any(p => p.Role == PartRole.Arm);
            return !hasArms ? 1f : Math.Max(0.1f, Math.Max(right, left * 0.7f));
        }
    }

    private bool LegsHurt
    {
        get
        {
            for (var i = 0; i < Plan.Parts.Count; i++)
                if (Plan.Parts[i].Role == PartRole.Leg && (Lost(i) || Broken(i)))
                    return true;
            return false;
        }
    }

    // ---------------------------------------------------------------- snapshots

    /// <summary>
    /// A snapshot for clients: per part its health (0–255 of its most) and state, then blood and
    /// bleeding, and whether dead.
    /// </summary>
    public byte[] Encode()
    {
        var bytes = new byte[_health.Length * 2 + 3];
        for (var i = 0; i < _health.Length; i++)
        {
            bytes[i * 2] = (byte)Math.Round(255 * _health[i] / Plan.Parts[i].MaxHealth);
            bytes[i * 2 + 1] = (byte)_state[i];
        }
        var n = _health.Length * 2;
        bytes[n] = (byte)Math.Round(255 * Blood / Plan.Blood);
        bytes[n + 1] = (byte)Math.Min(255, Math.Round(Bleeding * 1000));
        bytes[n + 2] = (byte)(IsDead ? 1 : 0);
        return bytes;
    }

    /// <summary>Takes on a snapshot from <see cref="Encode"/> (a client's copy). Ignores one for another plan.</summary>
    public void Apply(byte[] bytes)
    {
        if (bytes.Length != _health.Length * 2 + 3)
            return;
        for (var i = 0; i < _health.Length; i++)
        {
            _health[i] = bytes[i * 2] / 255f * Plan.Parts[i].MaxHealth;
            _state[i] = (PartState)Math.Min(bytes[i * 2 + 1], (byte)PartState.Burnt);
        }
        var n = _health.Length * 2;
        Blood = bytes[n] / 255f * Plan.Blood;
        Bleeding = bytes[n + 1] / 1000f;
        IsDead = bytes[n + 2] != 0;
        Version++;
    }

    // ---------------------------------------------------------------- inside

    private void Lose(int part, PartState how, List<int> lost)
    {
        _health[part] = 0;
        _state[part] = how;
        lost.Add(part);
        // What hung from it goes with it (cut off at the elbow takes the forearm too).
        for (var i = part + 1; i < Plan.Parts.Count; i++)
        {
            if (Plan.Parts[i].Parent >= 0 && lost.Contains(Plan.Parts[i].Parent) && !Lost(i))
            {
                _health[i] = 0;
                _state[i] = how == PartState.Crushed ? PartState.Severed : how; // a crushed shoulder loses the arm below
                lost.Add(i);
            }
        }
    }

    private void Die(DamageKind kind)
    {
        if (IsDead)
            return;
        IsDead = true;
        CauseOfDeath = kind;
    }

    /// <summary>Shares over the parts of some roles, split evenly within a role (or weighted to the lower bones).</summary>
    private IEnumerable<(int Part, float Share)> RoleShares(params (PartRole Role, float Share, bool lowerFirst)[] roles)
    {
        foreach (var (role, share, lowerFirst) in roles)
        {
            var parts = Enumerable.Range(0, Plan.Parts.Count).Where(i => Plan.Parts[i].Role == role && !Lost(i)).ToList();
            if (parts.Count == 0)
                continue;
            // The lower bones take more (a fall lands on the shins and the hips first).
            var weights = parts.Select(i => lowerFirst && !parts.Any(j => Plan.Parts[j].Side == Plan.Parts[i].Side && Plan.Parts[j].Bottom < Plan.Parts[i].Bottom) ? 2f : 1f).ToList();
            var total = weights.Sum();
            for (var k = 0; k < parts.Count; k++)
                yield return (parts[k], share * weights[k] / total);
        }
    }
}
