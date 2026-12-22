"""SDK oficial da API pública do Contratos para Python 3.8+.

Um arquivo, só com a biblioteca padrão: copie ``contratos.py`` para o seu projeto.
Documentação: /desenvolvedores/#sdks. Referência das rotas: /desenvolvedores/openapi.json.

    from contratos import Contratos

    contratos = Contratos(api_key=os.environ["CONTRATOS_API_KEY"], base_url="https://app.exemplo.com.br")
    conta = contratos.get_account()

A chave dá acesso a todos os contratos da conta: use o SDK só no servidor.
"""

from __future__ import annotations

import hashlib
import hmac
import json
import platform
import socket
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from typing import Any, Dict, Iterator, Mapping, Optional, Tuple, Union

__all__ = ["Contratos", "ContratosError", "ContratosSignatureError", "verify_webhook", "SDK_VERSION"]

SDK_VERSION = "1.1.0"
_API_PATH = "/api/public/v1"


class ContratosError(Exception):
    """Erro da API (Problem Details) ou de rede. Use ``code`` para decidir o que fazer: é estável.

    ``title`` é legível em português e pode ser mostrado ao usuário.
    """

    def __init__(
        self,
        status: int,
        code: Optional[str],
        title: Optional[str],
        errors: Optional[Dict[str, Any]] = None,
        request_id: Optional[str] = None,
        retry_after: Optional[int] = None,
        contract_id: Optional[str] = None,
        body: Any = None,
    ) -> None:
        self.status = status  #: Status HTTP; 0 quando a resposta nem chegou (rede, tempo esgotado).
        self.code = code or (f"http_{status}" if status else "network_error")  #: Ex.: validation, quota_exceeded.
        self.title = title or f"Erro {status or 'de rede'} na API do Contratos"
        self.errors = errors or {}  #: Erros por campo: {"signers[0].email": ["E-mail inválido."]}.
        self.request_id = request_id  #: X-Request-Id: ache a chamada em Integrações → Chamadas da API.
        self.retry_after = retry_after  #: Segundos para tentar de novo, no 429.
        self.contract_id = contract_id  #: Em POST /contracts com send, quando o rascunho foi criado mas não enviado.
        self.body = body  #: O corpo inteiro do erro, como veio.
        super().__init__(self.title)

    def __repr__(self) -> str:
        return f"ContratosError(status={self.status!r}, code={self.code!r}, title={self.title!r}, request_id={self.request_id!r})"


class ContratosSignatureError(Exception):
    """A assinatura de um webhook não confere (segredo errado, corpo alterado ou evento antigo)."""


def _normalize_base_url(base_url: str) -> str:
    if not base_url:
        raise ValueError("Informe base_url: o endereço do Contratos, ex.: https://app.exemplo.com.br")
    trimmed = base_url.rstrip("/")
    return trimmed if trimmed.endswith(_API_PATH) else trimmed + _API_PATH


def _query(params: Optional[Mapping[str, Any]]) -> str:
    pairs = []
    for key, value in (params or {}).items():
        if value is None or value == "":
            continue
        # tag e field podem repetir: tag=VIP&tag=Renovação
        for item in value if isinstance(value, (list, tuple)) else [value]:
            if isinstance(item, bool):
                item = "true" if item else "false"
            elif hasattr(item, "isoformat"):
                item = item.isoformat()
            pairs.append((key, str(item)))
    return "?" + urllib.parse.urlencode(pairs) if pairs else ""


def _id(value: Optional[str], name: str = "id") -> str:
    if not value:
        raise ValueError(f"Informe {name}.")
    return urllib.parse.quote(str(value), safe="")


class Contratos:
    """Cliente da API pública.

    :param api_key: chave criada em Integrações (``ctr_…`` ou, para testes, ``ctr_test_…``).
    :param base_url: endereço do Contratos (com ou sem ``/api/public/v1``).
    :param timeout: segundos de cada tentativa.
    :param max_retries: novas tentativas em 429, 5xx e falhas de rede (veja :meth:`request`).
    :param user_agent: acrescentado ao User-Agent (ex.: ``meu-crm/2.1``).
    """

    def __init__(
        self,
        api_key: str,
        base_url: str,
        timeout: float = 30,
        max_retries: int = 2,
        user_agent: Optional[str] = None,
    ) -> None:
        if not api_key:
            raise ValueError("Informe api_key: a chave criada em Integrações (ctr_…).")
        self.api_key = api_key
        self.base_url = _normalize_base_url(base_url)
        self.timeout = timeout
        self.max_retries = max(0, max_retries)
        self.user_agent = f"contratos-python/{SDK_VERSION} python/{platform.python_version()}" + (f" {user_agent}" if user_agent else "")

    @property
    def is_test_mode(self) -> bool:
        """Chave de teste (``ctr_test_…``): contratos simulados, sem cota e sem mensagem para ninguém."""
        return self.api_key.startswith("ctr_test_")

    def request(
        self,
        method: str,
        path: str,
        body: Any = None,
        params: Optional[Mapping[str, Any]] = None,
        idempotency_key: Optional[str] = None,
        binary: bool = False,
        files: Optional[Mapping[str, Tuple[str, bytes, str]]] = None,
    ) -> Any:
        """Chamada genérica, para rotas novas que o SDK ainda não tem.

        Tenta de novo sozinho em 429 (esperando o ``Retry-After``) e, em GET ou com ``idempotency_key``,
        também em 5xx e falhas de rede. Devolve o JSON, ``bytes`` com ``binary=True`` ou ``None`` sem corpo.
        Com ``files`` (campo -> nome, conteúdo e tipo), o corpo vai em ``multipart/form-data``, com o JSON no campo ``data``.
        """
        url = self.base_url + path + _query(params)
        headers = {
            "Authorization": f"Bearer {self.api_key}",
            "Accept": "application/pdf" if binary else "application/json",
            "User-Agent": self.user_agent,
        }
        data = None
        if files:
            data, headers["Content-Type"] = _multipart(body, files)
        elif body is not None:
            headers["Content-Type"] = "application/json"
            data = json.dumps(body, ensure_ascii=False, default=str).encode("utf-8")
        if idempotency_key:
            headers["Idempotency-Key"] = str(idempotency_key)
        retry_safe = method == "GET" or bool(idempotency_key)

        attempt = 0
        while True:
            req = urllib.request.Request(url, data=data, headers=headers, method=method)
            try:
                with urllib.request.urlopen(req, timeout=self.timeout) as res:
                    raw = res.read()
                    if binary:
                        return raw
                    return json.loads(raw.decode("utf-8")) if raw else None
            except urllib.error.HTTPError as e:
                status = e.code
                raw = e.read()
                retry_after = _int(e.headers.get("Retry-After"))
                # 429 é recusado antes de qualquer efeito: dá para repetir qualquer chamada.
                retryable = status == 429 or (retry_safe and status >= 500)
                if retryable and attempt < self.max_retries:
                    time.sleep(min(retry_after or 1, 60) if status == 429 else 0.5 * 2 ** attempt)
                    attempt += 1
                    continue
                try:
                    problem = json.loads(raw.decode("utf-8")) if raw else {}
                except ValueError:
                    problem = {"title": raw.decode("utf-8", "replace")}
                if not isinstance(problem, dict):
                    problem = {}
                raise ContratosError(
                    status=status,
                    code=problem.get("code"),
                    title=problem.get("title"),
                    errors=problem.get("errors"),
                    request_id=e.headers.get("X-Request-Id") or problem.get("traceId"),
                    retry_after=retry_after,
                    contract_id=problem.get("contractId"),
                    body=problem,
                ) from None
            except (urllib.error.URLError, socket.timeout, TimeoutError, ConnectionError) as e:
                if retry_safe and attempt < self.max_retries:
                    time.sleep(0.5 * 2 ** attempt)
                    attempt += 1
                    continue
                timed_out = isinstance(e, (socket.timeout, TimeoutError)) or isinstance(getattr(e, "reason", None), socket.timeout)
                raise ContratosError(
                    status=0,
                    code="timeout" if timed_out else "network_error",
                    title=f"A API não respondeu em {self.timeout} s." if timed_out else f"Falha de rede ao chamar a API: {e}",
                ) from e

    # ---------- Conta ----------

    def get_account(self) -> Dict[str, Any]:
        """Conta, plano e quanto resta da cota (GET /account)."""
        return self.request("GET", "/account")

    # ---------- Templates ----------

    def list_templates(self) -> list:
        """Templates com versão publicada (GET /templates)."""
        return self.request("GET", "/templates")

    def get_template(self, template_id: str) -> Dict[str, Any]:
        """Variáveis, papéis e questionário do template (GET /templates/{id})."""
        return self.request("GET", f"/templates/{_id(template_id, 'template_id')}")

    # ---------- Contratos ----------

    def list_contracts(self, **params: Any) -> Dict[str, Any]:
        """Uma página de contratos (GET /contracts).

        Filtros com os nomes da API: ``status``, ``templateId``, ``externalReference``, ``q``, ``tag`` (lista),
        ``field`` (lista ``chave:valor``), ``approval``, ``department``, ``createdFrom``, ``createdTo``,
        ``updatedFrom``, ``sort``, ``include="signers"``, ``page``, ``pageSize``.
        """
        return self.request("GET", "/contracts", params=params)

    def iter_contracts(self, **params: Any) -> Iterator[Dict[str, Any]]:
        """Todos os contratos do filtro, página por página: ``for c in contratos.iter_contracts(status="sent")``."""
        page = params.pop("page", 1)
        params.setdefault("pageSize", 100)
        while True:
            result = self.list_contracts(page=page, **params)
            yield from result["items"]
            if not result.get("hasMore"):
                return
            page += 1

    def create_contract(self, contract: Mapping[str, Any], idempotency_key: Optional[str] = None) -> Dict[str, Any]:
        """Cria o contrato e, com ``"send": True``, envia na mesma chamada (POST /contracts).

        Passe ``idempotency_key`` (o id do pedido, por exemplo): repetir a chamada devolve o mesmo contrato.
        """
        return self.request("POST", "/contracts", body=dict(contract), idempotency_key=idempotency_key)

    def create_contract_from_pdf(
        self,
        contract: Mapping[str, Any],
        pdf: bytes,
        file_name: str = "documento.pdf",
        idempotency_key: Optional[str] = None,
    ) -> Dict[str, Any]:
        """Cria o contrato com um PDF pronto no lugar do template (POST /contracts com arquivo).

        ``contract`` tem os mesmos campos de :meth:`create_contract`, menos ``templateId``, ``additionalTemplateIds``
        e ``variables``. Sem ``title``, o nome do arquivo vira o título.
        """
        if not pdf:
            raise ValueError("Informe pdf: o conteúdo do arquivo, em bytes.")
        return self.request(
            "POST", "/contracts", body=dict(contract), idempotency_key=idempotency_key,
            files={"file": (file_name, bytes(pdf), "application/pdf")})

    def get_contract(self, contract_id: str) -> Dict[str, Any]:
        return self.request("GET", f"/contracts/{_id(contract_id, 'contract_id')}")

    def send_contract(self, contract_id: str, idempotency_key: Optional[str] = None) -> Dict[str, Any]:
        """Envia um rascunho (POST /contracts/{id}/send)."""
        return self.request("POST", f"/contracts/{_id(contract_id, 'contract_id')}/send", idempotency_key=idempotency_key)

    def cancel_contract(self, contract_id: str) -> Dict[str, Any]:
        return self.request("POST", f"/contracts/{_id(contract_id, 'contract_id')}/cancel")

    def update_contract_labels(self, contract_id: str, labels: Mapping[str, Any]) -> Dict[str, Any]:
        """Etiquetas (``tags``, troca a lista) e campos personalizados (``customFields``, só as chaves enviadas)."""
        return self.request("PUT", f"/contracts/{_id(contract_id, 'contract_id')}/labels", body=dict(labels))

    def set_contract_department(self, contract_id: str, department_id: Optional[str]) -> Dict[str, Any]:
        """Muda o departamento dono do contrato; ``None`` = toda a empresa."""
        return self.request("PUT", f"/contracts/{_id(contract_id, 'contract_id')}/department", body={"departmentId": department_id})

    def resend_signer_link(self, contract_id: str, signer_id: str) -> Dict[str, Any]:
        return self.request("POST", f"/contracts/{_id(contract_id, 'contract_id')}/signers/{_id(signer_id, 'signer_id')}/resend")

    def simulate_signer(self, contract_id: str, signer_id: str, action: str, reason: Optional[str] = None) -> Dict[str, Any]:
        """Só com chave de teste: faz o papel do signatário (``view``, ``sign``, ``decline``, ``delivery_failed``)."""
        body: Dict[str, Any] = {"action": action}
        if reason is not None:
            body["reason"] = reason
        return self.request(
            "POST", f"/contracts/{_id(contract_id, 'contract_id')}/signers/{_id(signer_id, 'signer_id')}/simulate", body=body)

    def list_contract_events(self, contract_id: str) -> list:
        """Linha do tempo do contrato."""
        return self.request("GET", f"/contracts/{_id(contract_id, 'contract_id')}/events")

    def get_contract_document(self, contract_id: str) -> bytes:
        """PDF enviado para assinatura, em bytes."""
        return self.request("GET", f"/contracts/{_id(contract_id, 'contract_id')}/document", binary=True)

    def get_signed_document(self, contract_id: str) -> bytes:
        """PDF assinado (depois do evento ``contract.signed_document_ready``), em bytes."""
        return self.request("GET", f"/contracts/{_id(contract_id, 'contract_id')}/signed-document", binary=True)

    def list_contract_fields(self) -> list:
        return self.request("GET", "/contract-fields")

    def list_contract_tags(self) -> list:
        return self.request("GET", "/contract-tags")

    def list_departments(self) -> list:
        return self.request("GET", "/departments")

    # ---------- Webhooks ----------

    def list_webhooks(self) -> list:
        return self.request("GET", "/webhooks")

    def create_webhook(self, webhook: Mapping[str, Any]) -> Dict[str, Any]:
        """Cadastra um endereço; o segredo (``secret``) só vem nesta resposta."""
        return self.request("POST", "/webhooks", body=dict(webhook))

    def delete_webhook(self, webhook_id: str) -> None:
        self.request("DELETE", f"/webhooks/{_id(webhook_id, 'webhook_id')}")

    def test_webhook(self, webhook_id: str) -> None:
        """Manda um evento ``webhook.test`` só para este endereço."""
        self.request("POST", f"/webhooks/{_id(webhook_id, 'webhook_id')}/test")

    # ---------- Embed de templates ----------

    def list_embed_origins(self) -> list:
        return self.request("GET", "/embed/origins")

    def create_embed_origin(self, origin: str) -> Dict[str, Any]:
        return self.request("POST", "/embed/origins", body={"origin": origin})

    def delete_embed_origin(self, origin_id: str) -> None:
        self.request("DELETE", f"/embed/origins/{_id(origin_id, 'origin_id')}")

    def create_embed_session(self, session: Optional[Mapping[str, Any]] = None) -> Dict[str, Any]:
        """Sessão para mostrar a tela de templates num iframe; o link abre uma vez."""
        return self.request("POST", "/embed/sessions", body=dict(session or {}))

    def revoke_embed_session(self, session_id: str) -> None:
        self.request("DELETE", f"/embed/sessions/{_id(session_id, 'session_id')}")


def _multipart(body: Any, files: Mapping[str, Tuple[str, bytes, str]]) -> Tuple[bytes, str]:
    boundary = uuid.uuid4().hex
    parts = [
        f'--{boundary}\r\nContent-Disposition: form-data; name="data"\r\n\r\n'.encode("ascii"),
        json.dumps(body, ensure_ascii=False, default=str).encode("utf-8"),
        b"\r\n",
    ]
    for field, (name, content, content_type) in files.items():
        # Aspas e quebras de linha no nome quebrariam o cabeçalho da parte.
        safe = name.replace('"', "%22").replace("\r", "%0D").replace("\n", "%0A")
        parts.append(
            f'--{boundary}\r\nContent-Disposition: form-data; name="{field}"; filename="{safe}"\r\n'
            f"Content-Type: {content_type}\r\n\r\n".encode("utf-8"))
        parts += [content, b"\r\n"]
    parts.append(f"--{boundary}--\r\n".encode("ascii"))
    return b"".join(parts), f"multipart/form-data; boundary={boundary}"


def _int(value: Optional[str]) -> Optional[int]:
    try:
        return int(value) if value else None
    except ValueError:
        return None


def verify_webhook(
    raw_body: Union[bytes, str],
    signature_header: Optional[str],
    secret: str,
    tolerance_seconds: int = 300,
    now: Optional[float] = None,
) -> Dict[str, Any]:
    """Confere a assinatura de um webhook e devolve o evento.

    :param raw_body: o corpo cru, exatamente como chegou (``request.get_data()`` no Flask), antes de converter o JSON.
    :param signature_header: o cabeçalho ``X-Contratos-Signature``.
    :param secret: o segredo do webhook (``whsec_…``).
    :raises ContratosSignatureError: quando não confere ou o evento é mais velho que a tolerância (5 min).
    """
    if not secret:
        raise ValueError("Informe o segredo do webhook (whsec_…).")
    parts = dict(p.strip().split("=", 1) for p in (signature_header or "").split(",") if "=" in p)
    body = raw_body.encode("utf-8") if isinstance(raw_body, str) else bytes(raw_body)
    timestamp = parts.get("t", "")
    if not parts.get("v1") or not timestamp.lstrip("-").isdigit():
        raise ContratosSignatureError("Cabeçalho X-Contratos-Signature ausente ou malformado.")
    expected = hmac.new(secret.encode("utf-8"), timestamp.encode("ascii") + b"." + body, hashlib.sha256).hexdigest()
    if not hmac.compare_digest(expected.encode("ascii"), parts["v1"].encode("utf-8")):
        raise ContratosSignatureError("A assinatura não confere: confira o segredo e use o corpo cru da requisição.")
    current = time.time() if now is None else now
    if abs(current - int(timestamp)) > tolerance_seconds:
        raise ContratosSignatureError("Evento fora da janela de tempo (possível reenvio de um evento antigo).")
    return json.loads(body.decode("utf-8"))
