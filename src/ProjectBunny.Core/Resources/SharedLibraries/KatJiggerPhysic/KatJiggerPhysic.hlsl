// MPhysicsEngine shared multi-character compute shader (up to 64 slots x 64 float4 state):
//   - ini[104].w = charSlot (0..63)
//   - Chest: Endfield Wiggle Bone model (Walk 1.0x, Run 1.2x, Sprint 2.5x, Skill 2.0x; ini[102..104])
//   - Butt/Leg: Boosted original MPhysics 2-stage glute angular + thigh translation springs (ini[105..106])

// ============================================================================
// USER TUNING CONSTANTS (Chinh nhanh o day)
// ============================================================================
// He so luc & goc toi da cho Nguc (Chest):
static const float CHEST_WALK_SCALE        = 1.00;  // Di bo (Walk)
static const float CHEST_RUN_SCALE         = 1.20;  // Chay thuong (Run)
static const float CHEST_SPRINT_SCALE      = 2.50;  // Chay nhanh (Sprint)
static const float CHEST_SKILL_SCALE       = 2.00;  // Tung skill / giat than manh

// Tu dong keo tan so lo xo Nguc bam sat nhip buoc chan that (0.85..1.00):
static const float CHEST_CADENCE_MATCH     = 0.94;  // Ty le bam nhip buoc chan that

// Do nhay rieng cua Nguc khi tung skill:
static const float CHEST_SKILL_ANG_GAIN    = 0.45;  // Luc xoay / van than tren
static const float CHEST_SKILL_LATERAL     = 0.65;  // Luc lao toi / giat lui / ngang
static const float CHEST_SKILL_PITCH_ONLY  = 0.55;  // 0.0 = lac ngang toi da, 1.0 = chi len-xuong

// He so luc & goc toi da cho Mong (Butt/Leg):
static const float BUTT_WALK_SCALE         = 1.00;  // Di bo (Walk)
static const float BUTT_RUN_SCALE          = 1.20;  // Chay thuong (Run)
static const float BUTT_SPRINT_SCALE       = 2.50;  // Chay nhanh (Sprint)
static const float BUTT_SKILL_SCALE        = 2.00;  // Tung skill / giat than manh

// Tu dong keo tan so lo xo Mong bam sat nhip buoc chan that (0.75..0.95):
static const float BUTT_CADENCE_MATCH      = 0.85;  // Ty le bam nhip buoc chan that

// Nguong goc dui & nhip buoc (dung chung cho ca nhan vat cao lan lun):
static const float GAIT_WALK_HZ            = 1.95;  // Nhip di bo toi da (buoc/giay)
static const float GAIT_SPRINT_HZ          = 4.00;  // Nhip sprint tham chieu (buoc/giay)
static const float GAIT_WALK_SWING         = 0.55;  // Goc mo dui di bo toi da (rad-equiv)
static const float GAIT_SPRINT_SWING       = 1.30;  // Goc mo dui sprint tham chieu
static const float DETECT_SKILL_MIN        = 4.20;  // Bat dau vao Skill
static const float DETECT_SKILL_MAX        = 7.20;  // Dat 100% Skill
// ============================================================================

struct Bone {
    float4 a;
    float4 b;
    float4 c;
};

struct MatrixRows {
    float4 a;
    float4 b;
    float4 c;
};

struct HullTri {
    float4 a;
    float4 b;
    float4 c;
};

Buffer<float4>               src0        : register(t30);
StructuredBuffer<float4>     src1        : register(t31);
StructuredBuffer<Bone>       src2        : register(t32);
StructuredBuffer<HullTri>    hull38      : register(t11);
StructuredBuffer<uint4>      mpConfig    : register(t12);
StructuredBuffer<float4>     mpCentroids : register(t13);
Texture1D<float4>            ini         : register(t120);

RWBuffer<float4>             dst0        : register(u0);
RWStructuredBuffer<float4>   dst1        : register(u1);
RWStructuredBuffer<Bone>     dst2        : register(u2);
RWStructuredBuffer<float4>   state       : register(u3);

static uint gStateBase = 0u;
float4 stGet(uint idx) { return state[gStateBase + idx]; }
void stSet(uint idx, float4 v) { state[gStateBase + idx] = v; }

#define MP_CONFIG_MAGIC         0x4D504853u

#define MP_CFG_HEADER           0u
#define MP_CFG_CHEST_A          1u
#define MP_CFG_CHEST_B          2u
#define MP_CFG_CHEST_LEG        3u
#define MP_CFG_LEG_A            4u
#define MP_CFG_LEG_B            5u
#define MP_CFG_LEG_C            6u
#define MP_CFG_HULL             7u

#define MP_BRANCH_CHEST         1u
#define MP_BRANCH_LEG           2u

#define MP_ROLE_CHEST_A         (1u << 0)
#define MP_ROLE_CHEST_B         (1u << 1)
#define MP_ROLE_CHEST_UPPER_A   (1u << 2)
#define MP_ROLE_CHEST_UPPER_B   (1u << 3)
#define MP_ROLE_CHEST_MIDDLE_A  (1u << 4)
#define MP_ROLE_CHEST_MIDDLE_B  (1u << 5)
#define MP_ROLE_CHEST_LOWER_A   (1u << 6)
#define MP_ROLE_CHEST_LOWER_B   (1u << 7)
#define MP_ROLE_LEG_UPPER_A     (1u << 8)
#define MP_ROLE_LEG_UPPER_B     (1u << 9)
#define MP_ROLE_LEG_REAR_A      (1u << 10)
#define MP_ROLE_LEG_REAR_B      (1u << 11)
#define MP_ROLE_GLUTE_LOWER_A   (1u << 12)
#define MP_ROLE_GLUTE_LOWER_B   (1u << 13)
#define MP_ROLE_GLUTE_UPPER_A   (1u << 14)
#define MP_ROLE_GLUTE_UPPER_B   (1u << 15)

static const uint  SUBSTEPS = 4;
static const float MAGIC    = 24044.0;

// Compact state layout (64 x float4):
static const uint STATE_STAMP            = 0;
static const uint STATE_PREV_M0          = 1;   // 1..3
static const uint STATE_PREV_TOP_CHEST   = 4;   // 4..6
static const uint STATE_PREV_TOP_LEG     = 7;   // 7..9
static const uint STATE_PREV_M38         = 10;  // 10..12
static const uint STATE_PREV_M137        = 13;  // 13..15
static const uint STATE_PREV_M154        = 16;  // 16..18
static const uint STATE_PREV_REL_OMEGA0  = 19;
static const uint STATE_PREV_VEL0        = 20;
static const uint STATE_WIG_THETA_A      = 21;
static const uint STATE_WIG_OMEGA_A      = 22;
static const uint STATE_WIG_THETA_B      = 23;
static const uint STATE_WIG_OMEGA_B      = 24;
static const uint STATE_WIG_ACCEL        = 25;
static const uint STATE_WIG_ALPHA        = 26;
static const uint STATE_WIG_GAIT         = 27;  // x=prevH, y=prevV, z=init, w=aGaitFilt
static const uint STATE_PREV_REL_OMEGA137 = 28;
static const uint STATE_PREV_REL_OMEGA154 = 29;
static const uint STATE_PREV_ORIGIN137   = 30;
static const uint STATE_PREV_ORIGIN154   = 31;
static const uint STATE_THETA153         = 32;  // gluteLower A
static const uint STATE_OMEGA153         = 33;
static const uint STATE_THETA159         = 34;  // gluteLower B
static const uint STATE_OMEGA159         = 35;
static const uint STATE_THETA64          = 36;  // gluteUpper A
static const uint STATE_OMEGA64          = 37;
static const uint STATE_THETA65          = 38;  // gluteUpper B
static const uint STATE_OMEGA65          = 39;
static const uint STATE_TRANS138         = 40;  // legUpper A
static const uint STATE_TVEL138          = 41;
static const uint STATE_TENV138          = 42;
static const uint STATE_TRANS160         = 43;  // legUpper B
static const uint STATE_TVEL160          = 44;
static const uint STATE_TENV160          = 45;
static const uint STATE_TRANS142         = 46;  // legRear A
static const uint STATE_TVEL142          = 47;
static const uint STATE_TENV142          = 48;
static const uint STATE_TRANS162         = 49;  // legRear B
static const uint STATE_TVEL162          = 50;
static const uint STATE_TENV162          = 51;
static const uint STATE_GAIT_ENV         = 52;  // x=stepTimer, y=lastSign, z=stepHz, w=swingAmp
static const uint STATE_SKILL_ENV        = 53;  // x=actionEnv, y=skillBlend
static const uint STATE_CLEAR_START      = 19;
static const uint STATE_CLEAR_END        = 53;

float3 clampLength(float3 v, float limit) {
    float len = length(v);
    if (len > limit && len > 1e-8)
        return v * (limit / len);
    return v;
}

float3 softClampLength(float3 v, float limit) {
    float len = length(v);
    if (len > 1e-8 && limit > 1e-8)
        return v / (1.0 + len / limit);
    return v;
}

float3 safeNormalize(float3 v) {
    float len = length(v);
    return (len > 1e-8) ? (v / len) : float3(1.0, 0.0, 0.0);
}

float3x3 rotationOf(MatrixRows m) {
    return float3x3(m.a.xyz, m.b.xyz, m.c.xyz);
}

float3x3 normalizedRotation(MatrixRows m) {
    float3x3 r = rotationOf(m);
    float s = length(float3(m.a.x, m.b.x, m.c.x));
    return r / max(s, 1e-6);
}

float3 matrixTranslation(MatrixRows m) {
    return float3(m.a.w, m.b.w, m.c.w);
}

float3 transformPoint(MatrixRows m, float3 p) {
    return float3(dot(m.a.xyz, p) + m.a.w,
                  dot(m.b.xyz, p) + m.b.w,
                  dot(m.c.xyz, p) + m.c.w);
}

bool finiteMatrix(MatrixRows m) {
    if (!all(isfinite(m.a)) || !all(isfinite(m.b)) || !all(isfinite(m.c)))
        return false;
    float det = determinant(rotationOf(m));
    return isfinite(det) && abs(det) > 0.1;
}

MatrixRows loadMatrix(uint variant, uint bone) {
    MatrixRows m;
    m.a = float4(0.0, 0.0, 0.0, 0.0);
    m.b = float4(0.0, 0.0, 0.0, 0.0);
    m.c = float4(0.0, 0.0, 0.0, 0.0);
    if (variant == 0) {
        uint baseRow = bone * 3;
        m.a = src0[baseRow + 0];
        m.b = src0[baseRow + 1];
        m.c = src0[baseRow + 2];
    } else if (variant == 16) {
        uint baseRow = bone * 3;
        m.a = src1[baseRow + 0];
        m.b = src1[baseRow + 1];
        m.c = src1[baseRow + 2];
    } else if (variant == 48) {
        Bone b = src2[bone];
        m.a = b.a;
        m.b = b.b;
        m.c = b.c;
    }
    return m;
}

void writeBoneMatrix(uint variant, uint bone, MatrixRows m) {
    if (variant == 0) {
        uint baseRow = bone * 3;
        dst0[baseRow + 0] = m.a;
        dst0[baseRow + 1] = m.b;
        dst0[baseRow + 2] = m.c;
    } else if (variant == 16) {
        uint baseRow = bone * 3;
        dst1[baseRow + 0] = m.a;
        dst1[baseRow + 1] = m.b;
        dst1[baseRow + 2] = m.c;
    } else if (variant == 48) {
        Bone b;
        b.a = m.a;
        b.b = m.b;
        b.c = m.c;
        dst2[bone] = b;
    }
}

MatrixRows loadStateMatrix(uint base) {
    MatrixRows m;
    m.a = stGet(base + 0);
    m.b = stGet(base + 1);
    m.c = stGet(base + 2);
    return m;
}

void storeStateMatrix(uint base, MatrixRows m) {
    stSet(base + 0, m.a);
    stSet(base + 1, m.b);
    stSet(base + 2, m.c);
}

void clearSpringStates() {
    [unroll]
    for (uint i = STATE_CLEAR_START; i <= STATE_CLEAR_END; ++i) {
        stSet(i, float4(0.0, 0.0, 0.0, 0.0));
    }
}

float3 rotationVector(float3x3 R) {
    float trace = R[0][0] + R[1][1] + R[2][2];
    float angle = acos(clamp((trace - 1.0) * 0.5, -1.0, 1.0));
    float s = sin(angle);
    float3 v = float3(R[2][1] - R[1][2],
                      R[0][2] - R[2][0],
                      R[1][0] - R[0][1]);
    if (s > 1e-4)
        return v * (0.5 * angle / s);
    return v * 0.5;
}

float3 angularVelocity(MatrixRows current, MatrixRows previous, float dt) {
    if (!finiteMatrix(current) || !finiteMatrix(previous))
        return float3(0.0, 0.0, 0.0);
    float3x3 delta = mul(rotationOf(current), transpose(rotationOf(previous)));
    return rotationVector(delta) / dt;
}

float3 centroidLinearAcceleration(MatrixRows current, MatrixRows previous,
                                  float3 restCentroid, float3 previousVelocity,
                                  float dt, out float3 currentVelocity) {
    float3 pCurrent = transformPoint(current, restCentroid);
    float3 pPrevious = transformPoint(previous, restCentroid);
    currentVelocity = (pCurrent - pPrevious) / dt;
    return (currentVelocity - previousVelocity) / dt;
}

float3x3 rotationFromVector(float3 v) {
    float angle = length(v);
    if (angle < 1e-6)
        return float3x3(1,0,0, 0,1,0, 0,0,1);

    float3 a = v / angle;
    float s = sin(angle);
    float c = cos(angle);
    float t = 1.0 - c;
    return float3x3(
        t*a.x*a.x + c,     t*a.x*a.y - s*a.z, t*a.x*a.z + s*a.y,
        t*a.x*a.y + s*a.z, t*a.y*a.y + c,     t*a.y*a.z - s*a.x,
        t*a.x*a.z - s*a.y, t*a.y*a.z + s*a.x, t*a.z*a.z + c);
}

MatrixRows rotateAbout(MatrixRows m, float3x3 R, float3 pivot) {
    float3 shift = pivot - mul(R, pivot);
    MatrixRows result;
    result.a = R[0][0] * m.a + R[0][1] * m.b + R[0][2] * m.c;
    result.b = R[1][0] * m.a + R[1][1] * m.b + R[1][2] * m.c;
    result.c = R[2][0] * m.a + R[2][1] * m.b + R[2][2] * m.c;
    result.a.w += shift.x;
    result.b.w += shift.y;
    result.c.w += shift.z;
    return result;
}

MatrixRows inverseAffine(MatrixRows m) {
    float3x3 r = rotationOf(m);
    float det = determinant(r);
    float3x3 cof = float3x3(cross(r[1], r[2]),
                            cross(r[2], r[0]),
                            cross(r[0], r[1]));
    float3x3 inv = transpose(cof) / det;
    float3 t = -mul(inv, float3(m.a.w, m.b.w, m.c.w));
    MatrixRows result;
    result.a = float4(inv[0], t.x);
    result.b = float4(inv[1], t.y);
    result.c = float4(inv[2], t.z);
    return result;
}

float3 closestPointOnTriangle(float3 p, float3 a, float3 b, float3 c) {
    float3 ab = b - a;
    float3 ac = c - a;
    float3 ap = p - a;
    float d1 = dot(ab, ap);
    float d2 = dot(ac, ap);
    if (d1 <= 0.0 && d2 <= 0.0)
        return a;

    float3 bp = p - b;
    float d3 = dot(ab, bp);
    float d4 = dot(ac, bp);
    if (d3 >= 0.0 && d4 <= d3)
        return b;

    float vc = d1 * d4 - d3 * d2;
    if (vc <= 0.0 && d1 >= 0.0 && d3 <= 0.0) {
        float v = d1 / (d1 - d3);
        return a + v * ab;
    }

    float3 cp = p - c;
    float d5 = dot(ab, cp);
    float d6 = dot(ac, cp);
    if (d6 >= 0.0 && d5 <= d6)
        return c;

    float vb = d5 * d2 - d1 * d6;
    if (vb <= 0.0 && d2 >= 0.0 && d6 <= 0.0) {
        float w = d2 / (d2 - d6);
        return a + w * ac;
    }

    float va = d3 * d6 - d5 * d4;
    if (va <= 0.0 && (d4 - d3) >= 0.0 && (d5 - d6) >= 0.0) {
        float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
        return b + w * (c - b);
    }

    float denom = 1.0 / (va + vb + vc);
    float v = vb * denom;
    float w = vc * denom;
    return a + ab * v + ac * w;
}

float3 nearestHull38Point(float3 p, uint triangleCount) {
    float best = 1e30;
    float3 bestPoint = p;
    [loop]
    for (uint i = 0; i < triangleCount; ++i) {
        HullTri tri = hull38[i];
        float3 cp = closestPointOnTriangle(p, tri.a.xyz, tri.b.xyz, tri.c.xyz);
        float d = dot(cp - p, cp - p);
        if (d < best) {
            best = d;
            bestPoint = cp;
        }
    }
    return bestPoint;
}

float2 updateResponseGate(float envPrev, float3 relative, float leak, float dt, float start, float full) {
    float env = min(envPrev * leak + length(relative) * dt, 4.0);
    float gate = 1.0;
    if (full > start)
        gate = smoothstep(start, full, env);
    return float2(env, gate);
}

float accelerationSwayGate(float3 alpha, float start, float full, float gain) {
    float value = length(alpha);
    float gate = 1.0;
    if (full > start)
        gate = smoothstep(start, full, value);
    return gate * max(gain, 0.0);
}

float accelerationStiffness(float baseStiffness, float accelerationGate, float gain) {
    return baseStiffness * (1.0 + clamp(accelerationGate * max(gain, 0.0), 0.0, 4.0));
}

void integrateAngularSpring(inout float3 theta, inout float3 omega, float3 target,
                            float stiffness, float damping, float maxAngle, float invMaxAngle,
                            float farCurveGain, float dt) {
    float step = dt / (float)SUBSTEPS;
    [unroll]
    for (uint s = 0; s < SUBSTEPS; ++s) {
        float uNew = saturate(length(theta) * invMaxAngle);
        float gain = 1.0 + (farCurveGain - 1.0) * smoothstep(0.0, 1.0, uNew);
        float k = stiffness * gain;
        float3 acceleration = k * (target - theta) - damping * omega;
        omega += acceleration * step;
        theta += omega * step;
    }

    if (!all(isfinite(theta)) || !all(isfinite(omega))) {
        theta = float3(0.0, 0.0, 0.0);
        omega = float3(0.0, 0.0, 0.0);
    }
    omega = clampLength(omega, 18.0);
    theta = clampLength(theta, maxAngle);
}

void integrateTranslateSpring(inout float3 offset, inout float3 velocity, float3 target,
                              float stiffness, float damping, float maxOffset,
                              float farGain, float dt) {
    float step = dt / (float)SUBSTEPS;
    [unroll]
    for (uint s = 0; s < SUBSTEPS; ++s) {
        float uNew = (maxOffset > 1e-5) ? saturate(length(offset) / maxOffset) : 0.0;
        float gain = 1.0 + (farGain - 1.0) * smoothstep(0.0, 1.0, uNew);
        float k = stiffness * gain;
        float3 acceleration = k * (target - offset) - damping * velocity;
        velocity += acceleration * step;
        offset += velocity * step;
    }

    if (!all(isfinite(offset)) || !all(isfinite(velocity))) {
        offset = float3(0.0, 0.0, 0.0);
        velocity = float3(0.0, 0.0, 0.0);
    }
    velocity = clampLength(velocity, 12.0);
    offset = clampLength(offset, maxOffset);
}

float3 chestPivot(MatrixRows m0, MatrixRows m27, MatrixRows m51,
                  float3 C0Rest, float3 CUpperARest, float3 CUpperBRest,
                  bool sideB) {
    float3 C0 = transformPoint(m0, C0Rest);
    float3 CUpperA = transformPoint(m27, CUpperARest);
    float3 CUpperB = transformPoint(m51, CUpperBRest);
    float3 CUpper = sideB ? CUpperB : CUpperA;
    float3 u = safeNormalize(CUpperB - CUpperA);
    return C0 + u * dot(CUpper - C0, u);
}

// Wiggle-bone angular spring integrated in parent-local space (used for Chest).
void wiggleStep(uint thetaIdx, uint omegaIdx, float3 armW, float3 accW, float3 alphaW,
                float3x3 parentRt, float gain, float angGain, float maxAngle,
                float k, float c, float dt, float pitchOnly) {
    float3 armL = mul(parentRt, armW);
    float armLen2 = max(dot(armL, armL), 1e-6);
    float3 armDir = armL * rsqrt(armLen2);
    float3 accL = mul(parentRt, accW);
    float3 alphaL = mul(parentRt, alphaW);
    float3 drive = cross(armL, -accL) / armLen2 * gain - alphaL * angGain;
    drive -= dot(drive, armDir) * armDir;

    float3 pitchAxis = cross(armDir, float3(0.0, 0.0, 1.0));
    float pitchLen = length(pitchAxis);
    pitchAxis = (pitchLen > 1e-4) ? (pitchAxis / pitchLen) : float3(1.0, 0.0, 0.0);
    drive = lerp(drive, dot(drive, pitchAxis) * pitchAxis, pitchOnly);
    float driveSoft = max(k * maxAngle * 2.2, 60.0);
    drive = clampLength(softClampLength(drive, driveSoft), 800.0);

    float3 theta = stGet(thetaIdx).xyz;
    float3 omega = stGet(omegaIdx).xyz;
    float h = dt / (float)SUBSTEPS;
    [unroll]
    for (uint s = 0; s < SUBSTEPS; ++s) {
        float3 acc = drive - k * theta - c * omega;
        omega += acc * h;
        theta += omega * h;
    }

    theta -= dot(theta, armDir) * armDir;
    omega -= dot(omega, armDir) * armDir;
    float pitchSnap = (pitchOnly > 0.995) ? 1.0 : saturate(pitchOnly * (1.0 - exp(-dt * 8.0)));
    theta = lerp(theta, dot(theta, pitchAxis) * pitchAxis, pitchSnap);
    omega = lerp(omega, dot(omega, pitchAxis) * pitchAxis, pitchSnap);

    float len = length(theta);
    if (len > maxAngle && len > 1e-6) {
        float3 n = theta / len;
        theta = n * maxAngle;
        float outward = dot(omega, n);
        if (outward > 0.0)
            omega -= outward * n;
    }
    if (!all(isfinite(theta)) || !all(isfinite(omega))) {
        theta = float3(0.0, 0.0, 0.0);
        omega = float3(0.0, 0.0, 0.0);
    }
    omega = clampLength(omega, 30.0);
    stSet(thetaIdx, float4(theta, 0.0));
    stSet(omegaIdx, float4(omega, 0.0));
}

void writeRotatedBone(uint variant, uint bone, float3x3 R, float3 pivot, float3 debugOffset) {
    MatrixRows m = loadMatrix(variant, bone);
    if (!finiteMatrix(m))
        return;
    MatrixRows o = rotateAbout(m, R, pivot);
    o.a.w += debugOffset.x;
    o.b.w += debugOffset.y;
    o.c.w += debugOffset.z;
    writeBoneMatrix(variant, bone, o);
}

[numthreads(64, 1, 1)]
void main(uint tid : SV_GroupIndex) {
    uint4 cfgHeader = mpConfig[MP_CFG_HEADER];
    if (cfgHeader.x != MP_CONFIG_MAGIC)
        return;

    uint gBranchMask       = cfgHeader.y;
    uint gRowCapacity      = cfgHeader.z;
    uint gBoneCapacity     = cfgHeader.w;
    uint gRoleFlags        = mpConfig[MP_CFG_LEG_C].z;
    uint gLegHullTriangles = mpConfig[MP_CFG_HULL].x;

    uint gChestTopBone     = mpConfig[MP_CFG_CHEST_A].x;
    uint gThoraxBone       = mpConfig[MP_CFG_CHEST_A].y;
    uint gChestABone       = mpConfig[MP_CFG_CHEST_A].z;
    uint gChestBBone       = mpConfig[MP_CFG_CHEST_A].w;
    uint gChestUpperABone  = mpConfig[MP_CFG_CHEST_B].x;
    uint gChestUpperBBone  = mpConfig[MP_CFG_CHEST_B].y;
    uint gChestMiddleABone = mpConfig[MP_CFG_CHEST_B].z;
    uint gChestMiddleBBone = mpConfig[MP_CFG_CHEST_B].w;
    uint gChestLowerABone  = mpConfig[MP_CFG_CHEST_LEG].x;
    uint gChestLowerBBone  = mpConfig[MP_CFG_CHEST_LEG].y;
    uint gLegTopBone       = mpConfig[MP_CFG_CHEST_LEG].z;
    uint gHipBone          = mpConfig[MP_CFG_CHEST_LEG].w;
    uint gThighABone       = mpConfig[MP_CFG_LEG_A].x;
    uint gThighBBone       = mpConfig[MP_CFG_LEG_A].y;
    uint gLegUpperABone    = mpConfig[MP_CFG_LEG_A].z;
    uint gLegUpperBBone    = mpConfig[MP_CFG_LEG_A].w;
    uint gLegRearABone     = mpConfig[MP_CFG_LEG_B].x;
    uint gLegRearBBone     = mpConfig[MP_CFG_LEG_B].y;
    uint gGluteLowerABone  = mpConfig[MP_CFG_LEG_B].z;
    uint gGluteLowerBBone  = mpConfig[MP_CFG_LEG_B].w;
    uint gGluteUpperABone  = mpConfig[MP_CFG_LEG_C].x;
    uint gGluteUpperBBone  = mpConfig[MP_CFG_LEG_C].y;

    float3 gC0      = mpCentroids[0].xyz;
    float3 gCUpperA = mpCentroids[1].xyz;
    float3 gCUpperB = mpCentroids[2].xyz;
    float3 gC137    = mpCentroids[3].xyz;
    float3 gC154    = mpCentroids[4].xyz;

    float4 ctl  = ini[101];
    float4 wig0 = ini[102];
    float4 wig1 = ini[103];
    float4 wig2 = ini[104];
    float4 but0 = ini[105];
    float4 but1 = ini[106];
    gStateBase = ((uint)clamp(wig2.w, 0.0, 63.0)) * 64u;

    float wigMode      = wig0.x;
    float wigOmegaN    = 6.2831853 * clamp(wig0.y, 0.2, 8.0);
    float wigDamping   = clamp(wig0.z, 0.0, 3.0);
    float wigGain      = clamp(wig0.w, 0.0, 4.0);
    float wigMaxAngle  = clamp(wig1.x, 0.0, 1.2);
    float wigAngGain   = clamp(wig1.y, 0.0, 4.0);
    float wigFilterTau = clamp(wig1.z, 0.001, 0.5);
    float wigLateral   = clamp(wig1.w, 0.0, 2.0);
    float wigTipBoost  = clamp(wig2.x, 0.0, 3.0);
    float wigPitchOnly = saturate(wig2.y);
    float wigGaitGain  = clamp(wig2.z, 0.0, 4.0);

    float buttGain      = clamp(but0.x, 0.0, 4.0);
    float buttGaitGain  = clamp(but0.y, 0.0, 4.0);
    float buttFreq      = clamp(but0.z, 0.2, 8.0);
    float buttDamping   = clamp(but0.w, 0.0, 3.0);
    float buttMaxAngle  = clamp(but1.x, 0.0, 1.2);
    float buttInherit   = clamp(but1.y, 0.0, 2.0);
    float buttTipBoost  = clamp(but1.z, 0.0, 3.0);

    uint variant = (uint)ctl.z;
    uint boneCount = 0;
    if (variant == 0) {
        uint rows0;
        src0.GetDimensions(rows0);
        boneCount = rows0 / 3;
    } else if (variant == 16) {
        uint rows16, stride16;
        src1.GetDimensions(rows16, stride16);
        boneCount = rows16 / 3;
    } else if (variant == 48) {
        uint bones48, stride48;
        src2.GetDimensions(bones48, stride48);
        boneCount = bones48;
    }

    bool chestActive = (gBranchMask & MP_BRANCH_CHEST) != 0u &&
                       gChestTopBone < boneCount && gThoraxBone < boneCount &&
                       gChestUpperABone < boneCount && gChestUpperBBone < boneCount;
    bool legActive   = (gBranchMask & MP_BRANCH_LEG) != 0u &&
                       gLegTopBone < boneCount && gHipBone < boneCount &&
                       gThighABone < boneCount && gThighBBone < boneCount;
    bool valid = chestActive || legActive;

    // Integrate spring state once per frame on thread 0.
    if (tid == 0) {
        float4 stamp = stGet(STATE_STAMP);
        bool reset = stamp.w != MAGIC ||
                     ctl.x < stamp.x ||
                     ctl.x - stamp.x > 4.0;

        if (!valid) {
            stSet(STATE_STAMP, float4(ctl.x, 0.0, 0.0, 0.0));
            clearSpringStates();
        } else if (reset) {
            MatrixRows m137Init = loadMatrix(variant, gThighABone);
            MatrixRows m154Init = loadMatrix(variant, gThighBBone);
            storeStateMatrix(STATE_PREV_M0, loadMatrix(variant, gThoraxBone));
            storeStateMatrix(STATE_PREV_TOP_CHEST, loadMatrix(variant, gChestTopBone));
            storeStateMatrix(STATE_PREV_TOP_LEG, loadMatrix(variant, gLegTopBone));
            storeStateMatrix(STATE_PREV_M38, loadMatrix(variant, gHipBone));
            storeStateMatrix(STATE_PREV_M137, m137Init);
            storeStateMatrix(STATE_PREV_M154, m154Init);
            stSet(STATE_STAMP, float4(ctl.x, 0.0, 0.0, MAGIC));
            clearSpringStates();
            stSet(STATE_PREV_ORIGIN137, float4(matrixTranslation(m137Init), 0.0));
            stSet(STATE_PREV_ORIGIN154, float4(matrixTranslation(m154Init), 0.0));
        } else if (ctl.x != stamp.x) {
            MatrixRows m0        = loadMatrix(variant, gThoraxBone);
            MatrixRows mTopChest = loadMatrix(variant, gChestTopBone);
            MatrixRows mTopLeg   = loadMatrix(variant, gLegTopBone);
            MatrixRows m38       = loadMatrix(variant, gHipBone);
            MatrixRows m137      = loadMatrix(variant, gThighABone);
            MatrixRows m154      = loadMatrix(variant, gThighBBone);

            if (ctl.y > 1e-5) {
                float dt = clamp(ctl.y, 0.001, 0.0333333);

                // Synthetic vertical gait bob + height-independent thigh-angle / cadence tracker.
                float aGait = 0.0;
                float aGaitFilt = 0.0;
                float stepHz = 0.0;
                float locoEffort = 0.0;
                float runT = 0.0;
                float sprintT = 0.0;
                float moveSuppress = 0.0;
                float skillBlend = 0.0;
                if (legActive && finiteMatrix(m38) && finiteMatrix(m137) && finiteMatrix(m154)) {
                    float3 fwdW = normalize(mul(rotationOf(m38), float3(0.0, -1.0, 0.0)));
                    float3 dirA = mul(normalizedRotation(m137), float3(0.0, 0.0, -1.0));
                    float3 dirB = mul(normalizedRotation(m154), float3(0.0, 0.0, -1.0));
                    float thighSwing = dot(dirA - dirB, fwdW);
                    if (!isfinite(thighSwing))
                        thighSwing = 0.0;
                    float stride = thighSwing * 0.42;
                    float hNow = -stride * stride;
                    float4 gs = stGet(STATE_WIG_GAIT);
                    float vNow = 0.0;
                    if (gs.z > 0.5) {
                        vNow = (hNow - gs.x) / dt;
                        aGait = (vNow - gs.y) / dt;
                    }
                    if (!isfinite(vNow))
                        vNow = 0.0;
                    if (!isfinite(aGait))
                        aGait = 0.0;
                    aGait = clamp(aGait, -140.0, 140.0);
                    float gFilt = 1.0 - exp(-dt / 0.025);
                    aGaitFilt = lerp(gs.w, clamp(aGait, -40.0, 40.0), gFilt);
                    if (!isfinite(aGaitFilt))
                        aGaitFilt = 0.0;
                    stSet(STATE_WIG_GAIT, float4(hNow, vNow, 1.0, aGaitFilt));

                    // Self-tracking footstep cadence (Hz via hysteresis 0-crossing) + thigh swing envelope.
                    float4 ge = stGet(STATE_GAIT_ENV);
                    float stepTimer = isfinite(ge.x) ? min(ge.x + dt, 2.0) : 0.0;
                    float lastSign  = isfinite(ge.y) ? ge.y : 0.0;
                    stepHz          = isfinite(ge.z) ? ge.z : 0.0;
                    float swingAmp  = isfinite(ge.w) ? ge.w : 0.0;

                    if (thighSwing > 0.18 && lastSign <= 0.0) {
                        if (lastSign < 0.0 && stepTimer >= 0.16 && stepTimer <= 1.10) {
                            float instHz = clamp(1.0 / stepTimer, 0.8, 5.5);
                            stepHz = (stepHz < 0.5) ? instHz : lerp(stepHz, instHz, 0.45);
                        }
                        stepTimer = 0.0;
                        lastSign = 1.0;
                    } else if (thighSwing < -0.18 && lastSign >= 0.0) {
                        if (lastSign > 0.0 && stepTimer >= 0.16 && stepTimer <= 1.10) {
                            float instHz = clamp(1.0 / stepTimer, 0.8, 5.5);
                            stepHz = (stepHz < 0.5) ? instHz : lerp(stepHz, instHz, 0.45);
                        }
                        stepTimer = 0.0;
                        lastSign = -1.0;
                    }
                    if (stepTimer > 0.70)
                        stepHz *= exp(-dt / 0.25);
                    if (stepTimer > 1.20)
                        lastSign = 0.0;

                    float absSwing = abs(thighSwing);
                    float ampTau = (absSwing > swingAmp) ? 0.12 : 0.45;
                    swingAmp = lerp(swingAmp, absSwing, 1.0 - exp(-dt / ampTau));
                    if (!isfinite(stepHz))
                        stepHz = 0.0;
                    if (!isfinite(swingAmp))
                        swingAmp = 0.0;
                    stSet(STATE_GAIT_ENV, float4(stepTimer, lastSign, stepHz, swingAmp));

                    float cadEx = saturate((stepHz - GAIT_WALK_HZ) / max(GAIT_SPRINT_HZ - GAIT_WALK_HZ, 0.2));
                    float swEx  = saturate((swingAmp - GAIT_WALK_SWING) / max(GAIT_SPRINT_SWING - GAIT_WALK_SWING, 0.1));
                    float cadValid = smoothstep(0.4, 0.9, stepHz);
                    locoEffort = saturate(lerp(swEx, 0.60 * cadEx + 0.40 * swEx, cadValid));
                    runT = saturate(locoEffort * 2.0);
                    sprintT = saturate((locoEffort - 0.5) * 2.0);
                    moveSuppress = smoothstep(0.15, 0.55, locoEffort);
                } else {
                    stSet(STATE_WIG_GAIT, float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_GAIT_ENV, float4(0.0, 0.0, 0.0, 0.0));
                }

                // ===== 1. Chest Wiggle (Walk 1.0x, Run 1.2x, Sprint 2.5x, Skill 2.0x) =====
                MatrixRows m27 = loadMatrix(variant, gChestUpperABone);
                MatrixRows m51 = loadMatrix(variant, gChestUpperBBone);
                if (chestActive && wigMode > 0.5 && wigGain > 0.0 &&
                    finiteMatrix(m0) && finiteMatrix(m27) && finiteMatrix(m51)) {
                    MatrixRows prevM0 = loadStateMatrix(STATE_PREV_M0);
                    float3 omega0 = angularVelocity(m0, prevM0, dt);
                    float3 omegaHip = finiteMatrix(m38)
                        ? angularVelocity(m38, loadStateMatrix(STATE_PREV_M38), dt)
                        : angularVelocity(mTopChest, loadStateMatrix(STATE_PREV_TOP_CHEST), dt);
                    float3 omegaRel0 = clampLength(omega0 - omegaHip, 25.0);
                    float3 alpha0 = clampLength((omegaRel0 - stGet(STATE_PREV_REL_OMEGA0).xyz) / dt, 250.0);
                    stSet(STATE_PREV_REL_OMEGA0, float4(omegaRel0, 0.0));

                    float3 curVel0;
                    float3 linearAccel0 = clampLength(centroidLinearAcceleration(
                        m0, prevM0, gC0, stGet(STATE_PREV_VEL0).xyz, dt, curVel0), 180.0);
                    stSet(STATE_PREV_VEL0, float4(curVel0, 0.0));

                    // Skill / combat torso-action detector: Walk (~0.8), Run (~2.3), Sprint (~3.4), Skill (~5..18+).
                    float4 se = stGet(STATE_SKILL_ENV);
                    float instAction = length(omegaRel0) + 0.08 * length(linearAccel0);
                    if (!isfinite(instAction))
                        instAction = 0.0;
                    float actPrev = isfinite(se.x) ? se.x : 0.0;
                    float actTau = (instAction > actPrev) ? 0.03 : 0.45;
                    float actionEnv = lerp(actPrev, instAction, 1.0 - exp(-dt / actTau));
                    if (!isfinite(actionEnv))
                        actionEnv = 0.0;
                    float skillLo = DETECT_SKILL_MIN + 2.5 * moveSuppress;
                    float skillHi = DETECT_SKILL_MAX + 3.0 * moveSuppress;
                    skillBlend = smoothstep(skillLo, skillHi, actionEnv) * (1.0 - 0.85 * moveSuppress);
                    stSet(STATE_SKILL_ENV, float4(actionEnv, skillBlend, 0.0, 0.0));

                    float chestLocoScale  = lerp(lerp(CHEST_WALK_SCALE, CHEST_RUN_SCALE, runT), CHEST_SPRINT_SCALE, sprintT);
                    float chestSkillScale = lerp(CHEST_WALK_SCALE, CHEST_SKILL_SCALE, skillBlend);
                    float chestScale      = max(chestLocoScale, chestSkillScale);
                    float baseWigFreq     = wigOmegaN / 6.2831853;
                    float effWigFreq      = max(baseWigFreq, stepHz * CHEST_CADENCE_MATCH);
                    float chestFreqScale  = effWigFreq / max(baseWigFreq, 0.2);
                    float chestGaitSign   = lerp(1.0, -1.0, smoothstep(0.10, 0.30, locoEffort));
                    float effWigOmegaN    = 6.2831853 * effWigFreq;
                    float effWigGain      = wigGain * chestScale;
                    float effWigAngGain   = lerp(wigAngGain, max(wigAngGain, CHEST_SKILL_ANG_GAIN), skillBlend);
                    float effWigLateral   = lerp(wigLateral, max(wigLateral, CHEST_SKILL_LATERAL), skillBlend);
                    float effWigPitchOnly = lerp(wigPitchOnly, CHEST_SKILL_PITCH_ONLY, skillBlend);
                    float effWigMaxAngle  = min(wigMaxAngle * max(1.0, chestScale), 1.15);
                    float effWigFilterTau = max(wigFilterTau / max(chestFreqScale, lerp(1.0, 2.0, skillBlend)), 0.004);

                    float3x3 R0n = normalizedRotation(m0);
                    float3x3 R0t = transpose(R0n);
                    float3 upW = normalize(mul(R0n, float3(0.0, 0.0, 1.0)));
                    float3 gaitAcc = upW * (aGait * chestGaitSign * wigGaitGain);

                    float filt = 1.0 - exp(-dt / effWigFilterTau);
                    float3 accF = lerp(stGet(STATE_WIG_ACCEL).xyz, linearAccel0 + gaitAcc, filt);
                    float3 alpF = lerp(stGet(STATE_WIG_ALPHA).xyz, alpha0, filt);
                    if (!all(isfinite(accF)))
                        accF = float3(0.0, 0.0, 0.0);
                    if (!all(isfinite(alpF)))
                        alpF = float3(0.0, 0.0, 0.0);
                    stSet(STATE_WIG_ACCEL, float4(accF, 0.0));
                    stSet(STATE_WIG_ALPHA, float4(alpF, 0.0));

                    float3 accV = dot(accF, upW) * upW;
                    float3 accEff = accV + (accF - accV) * effWigLateral;
                    float wigK = effWigOmegaN * effWigOmegaN;
                    float wigC = 2.0 * wigDamping * effWigOmegaN;

                    float3 pivotA = chestPivot(m0, m27, m51, gC0, gCUpperA, gCUpperB, false);
                    float3 pivotB = chestPivot(m0, m27, m51, gC0, gCUpperA, gCUpperB, true);
                    float3 wigCA = transformPoint(m27, gCUpperA);
                    float3 wigCB = transformPoint(m51, gCUpperB);
                    wiggleStep(STATE_WIG_THETA_A, STATE_WIG_OMEGA_A, wigCA - pivotA, accEff, alpF,
                               R0t, effWigGain, effWigAngGain, effWigMaxAngle, wigK, wigC, dt, effWigPitchOnly);
                    wiggleStep(STATE_WIG_THETA_B, STATE_WIG_OMEGA_B, wigCB - pivotB, accEff, alpF,
                               R0t, effWigGain, effWigAngGain, effWigMaxAngle, wigK, wigC, dt, effWigPitchOnly);
                } else {
                    stSet(STATE_PREV_REL_OMEGA0, float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_PREV_VEL0,       float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_THETA_A,     float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_OMEGA_A,     float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_THETA_B,     float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_OMEGA_B,     float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_ACCEL,       float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_WIG_ALPHA,       float4(0.0, 0.0, 0.0, 0.0));
                    stSet(STATE_SKILL_ENV,       float4(0.0, 0.0, 0.0, 0.0));
                }

                // ===== 2. Original MPhysics Butt/Leg (boosted & slider-driven) =====
                if (legActive && buttGain > 0.0 && finiteMatrix(m38) && finiteMatrix(m137) && finiteMatrix(m154)) {
                    float3 omegaTopLeg = angularVelocity(mTopLeg, loadStateMatrix(STATE_PREV_TOP_LEG), dt);
                    float3 rel137 = angularVelocity(m137, loadStateMatrix(STATE_PREV_M137), dt) - omegaTopLeg;
                    float3 rel154 = angularVelocity(m154, loadStateMatrix(STATE_PREV_M154), dt) - omegaTopLeg;
                    float3 gameAlpha137 = (rel137 - stGet(STATE_PREV_REL_OMEGA137).xyz) / dt;
                    float3 gameAlpha154 = (rel154 - stGet(STATE_PREV_REL_OMEGA154).xyz) / dt;
                    stSet(STATE_PREV_REL_OMEGA137, float4(rel137, 0.0));
                    stSet(STATE_PREV_REL_OMEGA154, float4(rel154, 0.0));

                    float swayGate137 = accelerationSwayGate(gameAlpha137, 0.4, 18.0, 1.2);
                    float swayGate154 = accelerationSwayGate(gameAlpha154, 0.4, 18.0, 1.2);

                    // Glute spring parameters derived from the 5 Butt sliders + cadence-tracking scales.
                    float buttLocoScale  = lerp(lerp(BUTT_WALK_SCALE, BUTT_RUN_SCALE, runT), BUTT_SPRINT_SCALE, sprintT);
                    float buttSkillScale = lerp(BUTT_WALK_SCALE, BUTT_SKILL_SCALE, skillBlend);
                    float buttScale      = max(buttLocoScale, buttSkillScale);
                    float effButtGain    = buttGain * buttScale;
                    float effButtFreq    = max(buttFreq, stepHz * BUTT_CADENCE_MATCH);
                    float effButtMaxAng  = min(buttMaxAngle * max(1.0, buttScale), 1.10);

                    float baseK       = (6.2831853 * effButtFreq) * (6.2831853 * effButtFreq) * 0.35;
                    float gluteDamp   = 2.0 * buttDamping * sqrt(baseK);
                    float gluteLag1   = 0.018 * effButtGain;
                    float gluteLag2   = 0.008 * effButtGain;
                    float invMaxGlute = (effButtMaxAng > 1e-5) ? (1.0 / effButtMaxAng) : 0.0;
                    float softLim     = effButtMaxAng * 0.78;
                    float3 hipPitchW  = mul(normalizedRotation(m38), float3(1.0, 0.0, 0.0));
                    float3 gaitTarget = hipPitchW * (-aGaitFilt * 0.007 * buttGaitGain * effButtGain);

                    // Stage 1: gluteLower A (86) & B (80), driven by thigh angular accel + vertical bob.
                    float3 th153 = stGet(STATE_THETA153).xyz;
                    float3 om153 = stGet(STATE_OMEGA153).xyz;
                    float3 prevOm153 = om153;
                    float3 va153 = gameAlpha137 * buttInherit;
                    float g153 = accelerationSwayGate(va153, 0.25, 28.0, 1.0);
                    float3 t153 = softClampLength(-va153 * gluteLag1 * g153 * 1.4 + gaitTarget, softLim);
                    float k153 = accelerationStiffness(baseK, g153, 0.6);
                    integrateAngularSpring(th153, om153, t153, k153, gluteDamp, effButtMaxAng, invMaxGlute, 3.5, dt);
                    float3 springAlpha153 = (om153 - prevOm153) / dt;
                    stSet(STATE_THETA153, float4(th153, 0.0));
                    stSet(STATE_OMEGA153, float4(om153, 0.0));

                    float3 th159 = stGet(STATE_THETA159).xyz;
                    float3 om159 = stGet(STATE_OMEGA159).xyz;
                    float3 prevOm159 = om159;
                    float3 va159 = gameAlpha154 * buttInherit;
                    float g159 = accelerationSwayGate(va159, 0.25, 28.0, 1.0);
                    float3 t159 = softClampLength(-va159 * gluteLag1 * g159 * 1.4 + gaitTarget, softLim);
                    float k159 = accelerationStiffness(baseK, g159, 0.6);
                    integrateAngularSpring(th159, om159, t159, k159, gluteDamp, effButtMaxAng, invMaxGlute, 3.5, dt);
                    float3 springAlpha159 = (om159 - prevOm159) / dt;
                    stSet(STATE_THETA159, float4(th159, 0.0));
                    stSet(STATE_OMEGA159, float4(om159, 0.0));

                    // Stage 2: gluteUpper A (93) & B (92), secondary wave driven by Stage 1 spring accel + follow.
                    float3 th64 = stGet(STATE_THETA64).xyz;
                    float3 om64 = stGet(STATE_OMEGA64).xyz;
                    float g64 = accelerationSwayGate(springAlpha153, 0.25, 35.0, 1.0);
                    float3 t64 = softClampLength(-springAlpha153 * gluteLag2 * g64 * 1.2 + th153 * 0.65, softLim);
                    float k64 = accelerationStiffness(baseK, g64, 0.6);
                    integrateAngularSpring(th64, om64, t64, k64, gluteDamp, effButtMaxAng, invMaxGlute, 3.5, dt);
                    stSet(STATE_THETA64, float4(th64, 0.0));
                    stSet(STATE_OMEGA64, float4(om64, 0.0));

                    float3 th65 = stGet(STATE_THETA65).xyz;
                    float3 om65 = stGet(STATE_OMEGA65).xyz;
                    float g65 = accelerationSwayGate(springAlpha159, 0.25, 35.0, 1.0);
                    float3 t65 = softClampLength(-springAlpha159 * gluteLag2 * g65 * 1.2 + th159 * 0.65, softLim);
                    float k65 = accelerationStiffness(baseK, g65, 0.6);
                    integrateAngularSpring(th65, om65, t65, k65, gluteDamp, effButtMaxAng, invMaxGlute, 3.5, dt);
                    stSet(STATE_THETA65, float4(th65, 0.0));
                    stSet(STATE_OMEGA65, float4(om65, 0.0));

                    // Thigh-flesh 3D translation springs: legUpper (84/78) & legRear (69/65).
                    float3 rootLin = (matrixTranslation(m38) - matrixTranslation(loadStateMatrix(STATE_PREV_M38))) / dt;
                    float3 orig137 = matrixTranslation(m137);
                    float3 orig154 = matrixTranslation(m154);
                    float3 trRel138 = (orig137 - stGet(STATE_PREV_ORIGIN137).xyz) / dt - rootLin;
                    float3 trRel160 = (orig154 - stGet(STATE_PREV_ORIGIN154).xyz) / dt - rootLin;
                    stSet(STATE_PREV_ORIGIN137, float4(orig137, 0.0));
                    stSet(STATE_PREV_ORIGIN154, float4(orig154, 0.0));

                    float leak = exp(-dt / 0.20);
                    float maxScale = effButtMaxAng / 0.55;
                    float upMaxOff = clamp(0.035 * maxScale, 0.005, 0.06);
                    float reMaxOff = clamp(0.025 * maxScale, 0.004, 0.045);
                    float upKBase  = 55.0 * effButtFreq * effButtFreq;
                    float upDamp   = 2.0 * buttDamping * sqrt(upKBase);
                    float reKBase  = 28.0 * effButtFreq * effButtFreq;
                    float reDamp   = 2.0 * max(buttDamping, 0.20) * sqrt(reKBase);
                    float trGain   = effButtGain * buttGaitGain;

                    // Side A: legUpper 138 (84) & legRear 142 (69).
                    float2 gt138 = updateResponseGate(stGet(STATE_TENV138).x, trRel138, leak, dt, 0.001, 0.09);
                    stSet(STATE_TENV138, float4(gt138.x, 0.0, 0.0, 0.0));
                    float3 tt138 = softClampLength(-trRel138 * (0.012 * trGain) * gt138.y * swayGate137, upMaxOff);
                    float3 tr138 = stGet(STATE_TRANS138).xyz;
                    float3 tv138 = stGet(STATE_TVEL138).xyz;
                    integrateTranslateSpring(tr138, tv138, tt138,
                                             accelerationStiffness(upKBase, swayGate137, 0.6),
                                             upDamp, upMaxOff, 4.0, dt);
                    stSet(STATE_TRANS138, float4(tr138, 0.0));
                    stSet(STATE_TVEL138,  float4(tv138, 0.0));

                    float2 gt142 = updateResponseGate(stGet(STATE_TENV142).x, trRel138, leak, dt, 0.002, 0.14);
                    stSet(STATE_TENV142, float4(gt142.x, 0.0, 0.0, 0.0));
                    float3 tt142 = softClampLength(-trRel138 * (0.08 * trGain) * gt142.y * swayGate137, reMaxOff);
                    float3 tr142 = stGet(STATE_TRANS142).xyz;
                    float3 tv142 = stGet(STATE_TVEL142).xyz;
                    integrateTranslateSpring(tr142, tv142, tt142,
                                             accelerationStiffness(reKBase, swayGate137, 0.6),
                                             reDamp, reMaxOff, 4.0, dt);
                    stSet(STATE_TRANS142, float4(tr142, 0.0));
                    stSet(STATE_TVEL142,  float4(tv142, 0.0));

                    // Side B: legUpper 160 (78) & legRear 162 (65).
                    float2 gt160 = updateResponseGate(stGet(STATE_TENV160).x, trRel160, leak, dt, 0.001, 0.09);
                    stSet(STATE_TENV160, float4(gt160.x, 0.0, 0.0, 0.0));
                    float3 tt160 = softClampLength(-trRel160 * (0.012 * trGain) * gt160.y * swayGate154, upMaxOff);
                    float3 tr160 = stGet(STATE_TRANS160).xyz;
                    float3 tv160 = stGet(STATE_TVEL160).xyz;
                    integrateTranslateSpring(tr160, tv160, tt160,
                                             accelerationStiffness(upKBase, swayGate154, 0.6),
                                             upDamp, upMaxOff, 4.0, dt);
                    stSet(STATE_TRANS160, float4(tr160, 0.0));
                    stSet(STATE_TVEL160,  float4(tv160, 0.0));

                    float2 gt162 = updateResponseGate(stGet(STATE_TENV162).x, trRel160, leak, dt, 0.002, 0.14);
                    stSet(STATE_TENV162, float4(gt162.x, 0.0, 0.0, 0.0));
                    float3 tt162 = softClampLength(-trRel160 * (0.08 * trGain) * gt162.y * swayGate154, reMaxOff);
                    float3 tr162 = stGet(STATE_TRANS162).xyz;
                    float3 tv162 = stGet(STATE_TVEL162).xyz;
                    integrateTranslateSpring(tr162, tv162, tt162,
                                             accelerationStiffness(reKBase, swayGate154, 0.6),
                                             reDamp, reMaxOff, 4.0, dt);
                    stSet(STATE_TRANS162, float4(tr162, 0.0));
                    stSet(STATE_TVEL162,  float4(tv162, 0.0));
                } else {
                    [unroll]
                    for (uint li = STATE_PREV_REL_OMEGA137; li <= STATE_TENV162; ++li) {
                        stSet(li, float4(0.0, 0.0, 0.0, 0.0));
                    }
                    stSet(STATE_PREV_ORIGIN137, float4(matrixTranslation(m137), 0.0));
                    stSet(STATE_PREV_ORIGIN154, float4(matrixTranslation(m154), 0.0));
                }
            }

            storeStateMatrix(STATE_PREV_M0, m0);
            storeStateMatrix(STATE_PREV_TOP_CHEST, mTopChest);
            storeStateMatrix(STATE_PREV_TOP_LEG, mTopLeg);
            storeStateMatrix(STATE_PREV_M38, m38);
            storeStateMatrix(STATE_PREV_M137, m137);
            storeStateMatrix(STATE_PREV_M154, m154);
            stSet(STATE_STAMP, float4(ctl.x, 0.0, 0.0, MAGIC));
        }
    }

    // Copy full input palette to output palette in parallel across 64 threads.
    if (variant == 0) {
        uint rows0;
        src0.GetDimensions(rows0);
        for (uint i = tid; i < gRowCapacity; i += 64) {
            dst0[i] = (i < rows0) ? src0[i] : float4(0.0, 0.0, 0.0, 0.0);
        }
    } else if (variant == 16) {
        uint rows16, stride16;
        src1.GetDimensions(rows16, stride16);
        for (uint i = tid; i < gRowCapacity; i += 64) {
            dst1[i] = (i < rows16) ? src1[i] : float4(0.0, 0.0, 0.0, 0.0);
        }
    } else if (variant == 48) {
        uint bones48, stride48;
        src2.GetDimensions(bones48, stride48);
        for (uint i = tid; i < gBoneCapacity; i += 64) {
            Bone b;
            if (i < bones48) {
                b = src2[i];
            } else {
                b.a = float4(0.0, 0.0, 0.0, 0.0);
                b.b = float4(0.0, 0.0, 0.0, 0.0);
                b.c = float4(0.0, 0.0, 0.0, 0.0);
            }
            dst2[i] = b;
        }
    }

    GroupMemoryBarrierWithGroupSync();

    // Output pass on thread 0.
    if (tid == 0 && valid) {
        // 1. Chest wiggle output.
        if (chestActive && ((wigMode > 0.5 && wigGain > 0.0) || ctl.w > 0.5)) {
            MatrixRows m0  = loadMatrix(variant, gThoraxBone);
            MatrixRows m27 = loadMatrix(variant, gChestUpperABone);
            MatrixRows m51 = loadMatrix(variant, gChestUpperBBone);
            if (finiteMatrix(m0) && finiteMatrix(m27) && finiteMatrix(m51)) {
                float3 pivotA = chestPivot(m0, m27, m51, gC0, gCUpperA, gCUpperB, false);
                float3 pivotB = chestPivot(m0, m27, m51, gC0, gCUpperA, gCUpperB, true);
                float3x3 R0o = normalizedRotation(m0);
                float3 thA = (wigMode > 0.5) ? mul(R0o, stGet(STATE_WIG_THETA_A).xyz) : float3(0.0, 0.0, 0.0);
                float3 thB = (wigMode > 0.5) ? mul(R0o, stGet(STATE_WIG_THETA_B).xyz) : float3(0.0, 0.0, 0.0);
                float3x3 WA  = rotationFromVector(thA);
                float3x3 WB  = rotationFromVector(thB);
                float3x3 WAt = rotationFromVector(clampLength(thA * wigTipBoost, 1.25));
                float3x3 WBt = rotationFromVector(clampLength(thB * wigTipBoost, 1.25));

                float3 debugOffset = float3(0.0, 0.0, 0.0);
                if (ctl.w > 0.5) {
                    float phase = ctl.x * 0.15;
                    debugOffset = float3(sin(phase),
                                         sin(phase * 1.31 + 0.7),
                                         sin(phase * 0.77 + 1.9)) * 0.10;
                }

                if ((gRoleFlags & MP_ROLE_CHEST_A) != 0u && gChestABone < boneCount)
                    writeRotatedBone(variant, gChestABone, WAt, pivotA, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_B) != 0u && gChestBBone < boneCount)
                    writeRotatedBone(variant, gChestBBone, WBt, pivotB, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_UPPER_A) != 0u)
                    writeRotatedBone(variant, gChestUpperABone, WA, pivotA, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_UPPER_B) != 0u)
                    writeRotatedBone(variant, gChestUpperBBone, WB, pivotB, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_MIDDLE_A) != 0u && gChestMiddleABone < boneCount)
                    writeRotatedBone(variant, gChestMiddleABone, WAt, pivotA, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_MIDDLE_B) != 0u && gChestMiddleBBone < boneCount)
                    writeRotatedBone(variant, gChestMiddleBBone, WBt, pivotB, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_LOWER_A) != 0u && gChestLowerABone < boneCount)
                    writeRotatedBone(variant, gChestLowerABone, WAt, pivotA, debugOffset);
                if ((gRoleFlags & MP_ROLE_CHEST_LOWER_B) != 0u && gChestLowerBBone < boneCount)
                    writeRotatedBone(variant, gChestLowerBBone, WBt, pivotB, debugOffset);
            }
        }

        // 2. Original MPhysics butt/leg output (with glute boost to compensate for ~45% weight).
        if (legActive && buttGain > 0.0) {
            bool hasLegUpperA   = (gRoleFlags & MP_ROLE_LEG_UPPER_A) != 0u && gLegUpperABone < boneCount;
            bool hasLegUpperB   = (gRoleFlags & MP_ROLE_LEG_UPPER_B) != 0u && gLegUpperBBone < boneCount;
            bool hasLegRearA    = (gRoleFlags & MP_ROLE_LEG_REAR_A) != 0u && gLegRearABone < boneCount;
            bool hasLegRearB    = (gRoleFlags & MP_ROLE_LEG_REAR_B) != 0u && gLegRearBBone < boneCount;
            bool hasGluteLowerA = (gRoleFlags & MP_ROLE_GLUTE_LOWER_A) != 0u && gGluteLowerABone < boneCount;
            bool hasGluteLowerB = (gRoleFlags & MP_ROLE_GLUTE_LOWER_B) != 0u && gGluteLowerBBone < boneCount;
            bool hasGluteUpperA = (gRoleFlags & MP_ROLE_GLUTE_UPPER_A) != 0u && gGluteUpperABone < boneCount;
            bool hasGluteUpperB = (gRoleFlags & MP_ROLE_GLUTE_UPPER_B) != 0u && gGluteUpperBBone < boneCount;

            MatrixRows m38  = loadMatrix(variant, gHipBone);
            MatrixRows m137 = loadMatrix(variant, gThighABone);
            MatrixRows m154 = loadMatrix(variant, gThighBBone);
            if (finiteMatrix(m38) && finiteMatrix(m137) && finiteMatrix(m154)) {
                MatrixRows inv38 = inverseAffine(m38);
                float loBoost = buttTipBoost;
                float upBoost = max(1.0, buttTipBoost * 0.85);
                float3 zeroOff = float3(0.0, 0.0, 0.0);

                if (hasLegUpperA || hasLegRearA || hasGluteLowerA || hasGluteUpperA) {
                    float3 C137 = transformPoint(m137, gC137);
                    float3 P137 = transformPoint(
                        m38, nearestHull38Point(transformPoint(inv38, C137), gLegHullTriangles));

                    if (hasLegUpperA) {
                        MatrixRows leaf = loadMatrix(variant, gLegUpperABone);
                        if (finiteMatrix(leaf)) {
                            leaf.a.w += stGet(STATE_TRANS138).x;
                            leaf.b.w += stGet(STATE_TRANS138).y;
                            leaf.c.w += stGet(STATE_TRANS138).z;
                            writeBoneMatrix(variant, gLegUpperABone, leaf);
                        }
                    }
                    if (hasLegRearA) {
                        MatrixRows sib = loadMatrix(variant, gLegRearABone);
                        if (finiteMatrix(sib)) {
                            sib.a.w += stGet(STATE_TRANS142).x;
                            sib.b.w += stGet(STATE_TRANS142).y;
                            sib.c.w += stGet(STATE_TRANS142).z;
                            writeBoneMatrix(variant, gLegRearABone, sib);
                        }
                    }
                    if (hasGluteLowerA) {
                        float3x3 R153 = rotationFromVector(clampLength(stGet(STATE_THETA153).xyz * loBoost, 1.05));
                        writeRotatedBone(variant, gGluteLowerABone, R153, P137, zeroOff);
                    }
                    if (hasGluteUpperA) {
                        float3x3 R64 = rotationFromVector(clampLength(stGet(STATE_THETA64).xyz * upBoost, 0.85));
                        writeRotatedBone(variant, gGluteUpperABone, R64, P137, zeroOff);
                    }
                }

                if (hasLegUpperB || hasLegRearB || hasGluteLowerB || hasGluteUpperB) {
                    float3 C154 = transformPoint(m154, gC154);
                    float3 P154 = transformPoint(
                        m38, nearestHull38Point(transformPoint(inv38, C154), gLegHullTriangles));

                    if (hasLegUpperB) {
                        MatrixRows leaf = loadMatrix(variant, gLegUpperBBone);
                        if (finiteMatrix(leaf)) {
                            leaf.a.w += stGet(STATE_TRANS160).x;
                            leaf.b.w += stGet(STATE_TRANS160).y;
                            leaf.c.w += stGet(STATE_TRANS160).z;
                            writeBoneMatrix(variant, gLegUpperBBone, leaf);
                        }
                    }
                    if (hasLegRearB) {
                        MatrixRows sib = loadMatrix(variant, gLegRearBBone);
                        if (finiteMatrix(sib)) {
                            sib.a.w += stGet(STATE_TRANS162).x;
                            sib.b.w += stGet(STATE_TRANS162).y;
                            sib.c.w += stGet(STATE_TRANS162).z;
                            writeBoneMatrix(variant, gLegRearBBone, sib);
                        }
                    }
                    if (hasGluteLowerB) {
                        float3x3 R159 = rotationFromVector(clampLength(stGet(STATE_THETA159).xyz * loBoost, 1.05));
                        writeRotatedBone(variant, gGluteLowerBBone, R159, P154, zeroOff);
                    }
                    if (hasGluteUpperB) {
                        float3x3 R65 = rotationFromVector(clampLength(stGet(STATE_THETA65).xyz * upBoost, 0.85));
                        writeRotatedBone(variant, gGluteUpperBBone, R65, P154, zeroOff);
                    }
                }
            }
        }
    }
}
