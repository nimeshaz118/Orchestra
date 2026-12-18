"""Pure, versioned chat planning. No network, credentials, database or provider adapters."""
import re
from datetime import datetime, timedelta
from decimal import Decimal, ROUND_CEILING, localcontext
from functools import cached_property
from typing import Annotated, Literal
from uuid import UUID

from pydantic import AwareDatetime, BaseModel, ConfigDict, Field, model_validator
from pydantic.alias_generators import to_camel

Category = Literal["GENERAL_PURPOSE", "CODING"]
Money = Annotated[Decimal, Field(ge=0, max_digits=20, decimal_places=8, allow_inf_nan=False)]
Unit = Annotated[Decimal, Field(ge=0, le=1)]
Positive = Annotated[int, Field(strict=True, gt=0, le=2_147_483_647)]
Capability = Annotated[str, Field(pattern=r"^[a-z][a-z0-9_]{0,63}$")]


class Contract(BaseModel):
    model_config = ConfigDict(alias_generator=to_camel, extra="forbid", frozen=True,
                              validate_by_name=True, serialize_by_alias=True)


class Turn(Contract):
    role: Literal["user", "assistant"]
    content: str = Field(min_length=1, max_length=20_000)


class Candidate(Contract):
    model_id: UUID
    provider_id: UUID
    policy_id: UUID
    task_category: Category
    priority: Positive
    enabled: bool = Field(strict=True)
    department_allowed: bool = Field(strict=True)
    healthy: bool = Field(strict=True)
    capabilities: tuple[Capability, ...] = Field(max_length=64)
    context_limit: Positive
    pricing_id: UUID
    pricing_version: Positive
    effective_from: AwareDatetime
    effective_to: AwareDatetime | None
    input_usd_per_million: Money
    output_usd_per_million: Money
    quality: Unit | None
    latency_ms: Decimal | None = Field(ge=0, max_digits=12, decimal_places=2)
    measured_at: AwareDatetime | None


class PlanRequest(Contract):
    schema_version: Literal["v1"]
    intent_mode: Literal["offline", "nemotron"] = "offline"
    request_id: UUID
    correlation_id: UUID
    user_id: UUID
    conversation_id: UUID
    department_id: UUID | None
    role: Literal["USER", "ADMIN", "SUPER_ADMIN"]
    policy_version: str = Field(pattern="^[a-f0-9]{64}$")
    snapshot_at: AwareDatetime
    expires_at: AwareDatetime
    message: str = Field(min_length=1, max_length=20_000)
    recent_history: tuple[Turn, ...] = Field(max_length=12)
    max_input_tokens: int = Field(strict=True, gt=0, le=32_000)
    max_output_tokens: int = Field(strict=True, gt=0, le=4096)
    available_credits: Money
    credits_per_usd: Money = Field(gt=0)
    candidates: tuple[Candidate, ...] = Field(max_length=64)

    @model_validator(mode="after")
    def check_snapshot(self):
        if not self.message.strip() or (self.role == "USER") != (self.department_id is not None):
            raise ValueError("Missing message or scope")
        keys = {(c.model_id, c.task_category) for c in self.candidates}
        if len(keys) != len(self.candidates) or len({k[0] for k in keys}) > 32:
            raise ValueError("Duplicate model policy or too many distinct models")
        for model_id in {k[0] for k in keys}:
            # A category may change the policy and metrics, never the underlying provider or price.
            bindings = {(c.provider_id, c.pricing_id, c.pricing_version, c.input_usd_per_million,
                         c.output_usd_per_million) for c in self.candidates if c.model_id == model_id}
            if len(bindings) != 1:
                raise ValueError("Inconsistent model binding")
        if not timedelta(0) < self.expires_at - self.snapshot_at <= timedelta(minutes=2):
            raise ValueError("Invalid snapshot duration")
        return self

    @cached_property
    def input_bound(self) -> int:
        return len(self.message.encode()) + 24 + sum(len(t.content.encode()) + 8 for t in self.recent_history)


class Profile(Contract):
    task_category: Category
    required_capabilities: tuple[str, ...]
    retryable: bool = False
    complexity: Literal["low", "high"]
    reason: str


# Match requested actions before incidental language names. Only explicit follow-ups inherit context.
CODE = re.compile(
    r"\b(?:debug|refactor|implement|compile|traceback|stacktrace|syntaxerror|unittest)\b|"
    r"\b(?:write|fix|create|build|generate|optimi[sz]e|test|add|review|convert|repair|explain)\b"
    r"[^.!?\n]{0,120}\b(?:code|functions?|methods?|class(?:es)?|scripts?|queries|query|regex|sql|"
    r"algorithms?|unit tests?|tests?|api|bugs?|exceptions?|stack trace|errors?|programs?)\b|"
    r"\b(?:write|build|create|solve|convert)\b[^.!?\n]{0,100}\b(?:in|to) (?:python|javascript|java|c#|go|rust|typescript)"
)
SNIPPET = re.compile(r"```|\bdef\s+\w+\s*\(|\bfunction\s+\w+\s*\(|\bselect\s+.{1,160}\s+from\b")
FOLLOW_UP = re.compile(r"^(?:now |please )*(?:make (?:it|this) faster|fix (?:it|this)|optimi[sz]e it|try again|improve it)\b")


def classify(message: str, history: tuple[Turn, ...]) -> Profile:
    text = message.casefold().strip()
    coding = bool(CODE.search(text) or SNIPPET.search(text))
    reason = "EXPLICIT_CODE" if coding else "GENERAL_ACTION"
    if not coding and FOLLOW_UP.search(text):
        coding = any(SNIPPET.search(t.content.casefold()) for t in history[-2:])
        reason = "RECENT_CODE" if coding else "NEEDS_CLARIFICATION"
    multi_step = len(text) > 800 or bool(re.search(r"\b(?:then|and (?:add|test|explain|fix|implement|write))\b", text))
    return Profile(task_category="CODING" if coding else "GENERAL_PURPOSE",
                   required_capabilities=("chat", "coding") if coding else ("chat",),
                   complexity="high" if multi_step else "low", reason=reason)


class Ranked(Contract):
    model_id: UUID
    provider_id: UUID
    policy_id: UUID
    pricing_id: UUID
    pricing_version: int
    estimated_usd: Decimal
    estimated_credits: Decimal
    quality: Decimal
    speed: Decimal
    affordability: Decimal
    score: Decimal
    reason: str


class Exclusion(Contract):
    model_id: UUID
    policy_id: UUID
    reason: str


class Decision(Contract):
    schema_version: Literal["v1"] = "v1"
    rules_version: Literal["routing-v1"] = "routing-v1"
    request_id: UUID
    correlation_id: UUID
    policy_version: str
    profile: Profile
    estimated_input_tokens: int
    max_output_tokens: int
    ranked: tuple[Ranked, ...]
    fallback_model_ids: tuple[UUID, ...] = ()
    exclusions: tuple[Exclusion, ...]
    error: Literal["NO_ELIGIBLE_MODEL", "STALE_POLICY", "NEEDS_CLARIFICATION"] | None


# Quality, speed and affordability percentages. Proposed defaults in docs/week1.md.
WEIGHTS = {"GENERAL_PURPOSE": (40, 25, 35), "CODING": (60, 20, 20)}
ZERO = Decimal(0)


def estimate(request: PlanRequest, candidate: Candidate) -> tuple[Decimal, Decimal]:
    with localcontext() as context:
        context.prec = 60
        usd = (request.input_bound * candidate.input_usd_per_million +
               request.max_output_tokens * candidate.output_usd_per_million) / 1_000_000
        return usd, (usd * request.credits_per_usd).quantize(Decimal("0.00000001"), rounding=ROUND_CEILING)


def exclusion(request: PlanRequest, profile: Profile, candidate: Candidate, now: datetime) -> str | None:
    if not candidate.enabled:
        return "DISABLED"
    if not candidate.department_allowed:
        return "DEPARTMENT_DENIED"
    if candidate.task_category != profile.task_category:
        return "CATEGORY"
    if not set(profile.required_capabilities).issubset(candidate.capabilities):
        return "CAPABILITY"
    if not candidate.healthy:
        return "UNHEALTHY"
    if request.input_bound > request.max_input_tokens:
        return "INPUT_LIMIT"
    if request.input_bound + request.max_output_tokens > candidate.context_limit:
        return "CONTEXT_LIMIT"
    if (candidate.effective_from > request.snapshot_at or
            (candidate.effective_to is not None and max(request.snapshot_at, now) >= candidate.effective_to)):
        return "STALE_PRICE"
    if estimate(request, candidate)[1] > request.available_credits:
        return "BUDGET"
    return None


def score(request: PlanRequest, candidate: Candidate) -> Ranked:
    usd, cost = estimate(request, candidate)
    fresh = (candidate.latency_ms is not None and candidate.measured_at is not None and
             timedelta(0) <= request.snapshot_at - candidate.measured_at <= timedelta(hours=24))
    speed = max(ZERO, 1 - candidate.latency_ms / 1000) if fresh else ZERO
    quality, affordability = candidate.quality or ZERO, max(ZERO, 1 - cost)
    q, s, a = WEIGHTS[candidate.task_category]
    total = (quality * q + speed * s + affordability * a) / 100
    return Ranked(model_id=candidate.model_id, provider_id=candidate.provider_id, policy_id=candidate.policy_id,
                  pricing_id=candidate.pricing_id, pricing_version=candidate.pricing_version,
                  estimated_usd=usd, estimated_credits=cost, quality=quality, speed=speed,
                  affordability=affordability, score=total,
                  reason="BALANCED_SCORE" if fresh else "NO_SPEED_BONUS")


def plan(request: PlanRequest, now: datetime) -> Decision:
    """The offline preview deliberately cannot make an intent API call."""
    if request.intent_mode != "offline":
        raise ValueError("Online requests require the intent agent.")
    return rank(request, classify(request.message, request.recent_history), now)


def rank(request: PlanRequest, profile: Profile, now: datetime) -> Decision:
    eligible, excluded = [], []
    error = None
    if now < request.snapshot_at - timedelta(seconds=5) or now >= request.expires_at:
        error = "STALE_POLICY"
    elif profile.reason == "NEMOTRON_CLARIFY":
        error = "NEEDS_CLARIFICATION"
    else:
        for candidate in sorted(request.candidates, key=lambda c: (c.priority, c.policy_id)):
            reason = exclusion(request, profile, candidate, now)
            if reason:
                excluded.append(Exclusion(model_id=candidate.model_id, policy_id=candidate.policy_id, reason=reason))
            else:
                ranked = score(request, candidate)
                eligible.append((candidate.priority, ranked))
        if not eligible:
            error = "NO_ELIGIBLE_MODEL"
    eligible.sort(key=lambda row: (row[0], -row[1].score, row[1].estimated_credits, row[1].model_id))
    return Decision(request_id=request.request_id, correlation_id=request.correlation_id,
                    policy_version=request.policy_version, profile=profile, estimated_input_tokens=request.input_bound,
                    max_output_tokens=request.max_output_tokens, ranked=tuple(r for _, r in eligible),
                    exclusions=tuple(excluded), error=error)
