"""Versioned execution approvals for both chat modes. The gateway owns one-use redemption."""
import hashlib
import hmac
from datetime import UTC, datetime, timedelta
from typing import Literal
from uuid import UUID

from fastapi import HTTPException, Request
from pydantic import AwareDatetime, ConfigDict, Field, PrivateAttr, ValidationError, model_validator

from chat_orchestration import ChatRequest


class ApprovedChat(ChatRequest):
    model_config = ConfigDict(extra="forbid")
    schema_version: Literal["v1"] = Field(alias="schemaVersion")
    public_request_id: UUID = Field(alias="publicRequestId")
    attempt_id: UUID = Field(alias="attemptId")
    attempt_number: int = Field(alias="attemptNumber", strict=True, ge=1, le=3)
    correlation_id: UUID = Field(alias="correlationId")
    pricing_id: UUID = Field(alias="pricingId")
    pricing_version: int = Field(alias="pricingVersion", strict=True, gt=0)
    expires_at: AwareDatetime = Field(alias="expiresAt")
    stream: bool = Field(strict=True)
    _digest: str = PrivateAttr()

    @model_validator(mode="after")
    def check_approval(self):
        expected = self.public_request_id if self.attempt_number == 1 else self.attempt_id
        policy = self.routing_policy
        if (self.request_id != expected or len(self.candidates) != 1 or policy.allow_fallback
                or policy.preferred_model_ids or not policy.policy_id or not isinstance(policy.policy_version, str)
                or len(policy.policy_version) != 64 or self.max_output_tokens > 4096 or len(self.history) > 12
                or not self.candidates[0].context_limit or not self.service_restrictions.max_input_tokens
                or self.service_restrictions.max_input_tokens > 32000):
            raise ValueError("Invalid execution approval.")
        return self

    def claim(self) -> dict[str, str]:
        return {"requestId": str(self.public_request_id), "executionId": str(self.request_id),
                "attemptId": str(self.attempt_id), "digest": self._digest}


def signature(token: str, correlation: str, data: bytes) -> str:
    prefix = f"orchestra.execute.v1/{correlation}\n".encode()
    return hmac.digest(token.encode(), prefix + data, "sha256").hex()


async def approved_chat(request: Request, token: str, correlation: str, stream: bool) -> ApprovedChat:
    data = bytearray()
    async for chunk in request.stream():
        if len(data) + len(chunk) > 512_000:
            raise HTTPException(413, "Execution envelope too large.")
        data.extend(chunk)
    raw = bytes(data)
    supplied = request.headers.get("X-Execution-Signature", "")
    if not hmac.compare_digest(signature(token, correlation, raw).encode(), supplied.encode()):
        raise HTTPException(401, "Invalid execution signature.")
    try:
        body = ApprovedChat.model_validate_json(raw)
    except ValidationError:
        raise HTTPException(422, "Invalid execution envelope.") from None
    if body.stream != stream or str(body.correlation_id) != correlation:
        raise HTTPException(422, "Execution mismatch.")
    if not timedelta(0) < body.expires_at - datetime.now(UTC) <= timedelta(seconds=65):
        raise HTTPException(422, "Expired execution approval.")
    body._digest = hashlib.sha256(raw).hexdigest()
    return body
