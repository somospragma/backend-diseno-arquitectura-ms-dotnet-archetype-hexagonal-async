# Modelo de amenazas (STRIDE)

Alcance: el microservicio de cuentas y sus dependencias directas (Microsoft Entra ID, Azure Database for PostgreSQL, Azure Cache for Redis, Azure Service Bus, proveedor de credit score, Azure Key Vault). El despliegue (red, WAF, API gateway) es responsabilidad de la plataforma y se documenta aparte. Este documento se revisa en cada cambio de arquitectura o de dependencia.

## Diagrama de flujo de datos

```
Cliente --HTTPS--> [Gateway/WAF] --HTTPS--> [API Accounts] --TLS--> PostgreSQL
                                                  |--------TLS--> Redis
                                                  |--------TLS--> Credit score (HTTP externo)
                                                  |--------AMQP--> Service Bus (via outbox)
                                                  |--------HTTPS-> Key Vault (arranque / rotacion)
Cliente --OAuth 2.0--> Microsoft Entra ID (emite el token que la API valida)
```

Fronteras de confianza: Internet a gateway, gateway a API, API a cada servicio gestionado, API a proveedor externo.

## Amenazas y controles

| ID | STRIDE | Amenaza | Control implementado | Evidencia |
|---|---|---|---|---|
| T-01 | Spoofing | Un atacante llama a la API sin identidad o con un token falsificado. | JWT Bearer de Microsoft Entra ID con validacion de firma, emisor, audiencia y expiracion; `FallbackPolicy` deny-by-default; solo `/health/*` es anonimo. | `AuthorizationTests`, `JwtValidationTests` |
| T-02 | Spoofing | Reutilizar un token emitido para otra API. | Validacion de audiencia (`ClientId`); Microsoft.Identity.Web rechaza tokens sin `scp` ni `roles`. | `JwtValidationTests` |
| T-03 | Tampering | Modificar la cuenta de otro usuario cambiando el id (IDOR). | Autorizacion por objeto: el `oid` del token debe ser el `OwnerId` de la cuenta; el administrador es la unica excepcion. Listados filtrados por propietario. | `Account.EnsureAccessibleBy`, `AuthorizationTests` |
| T-04 | Tampering | Actualizaciones perdidas por escrituras concurrentes. | Concurrencia optimista: `ETag`/`If-Match`, 412 y 428. | `AccountsApiTests` |
| T-05 | Tampering | Alterar datos de entrada (inyeccion, payload gigante). | Validacion explicita por campo, consultas parametrizadas de EF Core, `LIKE` con escape, limite de body de 64 KiB. | `RequestValidator`, `EfAccountRepositoryTests` |
| T-06 | Repudiation | Negar haber eliminado una cuenta. | Baja logica con `deleted_at`, evento `ACCOUNT_DELETED` con id de correlacion y logs JSON con `oid`/correlacion. Solo el administrador elimina. | `DeleteAccountUseCase` |
| T-07 | Information disclosure | El correo (PII) aparece en respuestas o logs. | `[Sensitive]` + modificador JSON + `SensitiveScrubber` en el formateador de logs. | `SensitiveDataTests`, `JsonConsoleFormatterTests` |
| T-08 | Information disclosure | Errores con trazas o detalles internos. | Manejador global con ProblemDetails genericos y codigo de negocio; el detalle solo va al log. | `UnexpectedError_Returns500WithoutInternalDetails` |
| T-09 | Information disclosure | Secretos en el repositorio o en la imagen. | Key Vault con identidad administrada; sin secretos en `appsettings`; `gitleaks` en CI; `.env.example` sin valores. | `ci.yml`, `KeyVaultConfiguration` |
| T-10 | Information disclosure | Cabeceras permisivas o CORS abierto. | HSTS, CSP restrictiva, `nosniff`, `X-Frame-Options`; CORS con lista explicita (nunca `*`). | `CorsTests`, `AccountsApiTests` |
| T-11 | Denial of service | Inundar la API. | Rate limiting por llamador (429 con `Retry-After`), limite de body, paginacion acotada (max 100). | `RateLimitingTests` |
| T-12 | Denial of service | Un proveedor lento agota los hilos. | Timeouts por dependencia, bulkhead y circuit breaker en el cliente HTTP; pool de conexiones acotado en PostgreSQL; la cache nunca bloquea una operacion. | `CreditScoreResilienceTests` |
| T-13 | Denial of service | Repeticion de POST por reintentos del cliente. | `Idempotency-Key` con reserva unica en base de datos. | `IdempotencyTests` |
| T-14 | Elevation of privilege | Un usuario normal ejecuta operaciones de administrador. | Politica `AccountsAdmin` (App Role `Accounts.Admin`) en DELETE y verificacion repetida en el caso de uso. | `Delete_IsPrivileged_...` |
| T-15 | Elevation of privilege | Cadena de suministro: paquete o imagen comprometida. | Central Package Management con lockfiles, `NuGetAudit`, Trivy, Dependabot, SBOM, imagenes fijadas. | `ci.yml`, `Dockerfile` |
| T-16 | Tampering | Evento perdido o duplicado entre BD y broker. | Transactional outbox + despachador con reintentos y DLQ; `MessageId` = id del evento para deduplicar. | `UnitOfWorkAndOutboxTests` |

## Casos de abuso considerados

1. Enumeracion de cuentas probando ids: un id ajeno responde 403 (no filtra contenido); los ids son UUID v7 no secuenciales.
2. Reintentos agresivos de un cliente con timeout corto: `Idempotency-Key` evita duplicados; el rate limiting acota el volumen.
3. Un administrador comprometido: el borrado es logico y reversible a mano desde la base de datos; todo queda auditado por correlacion y evento.
4. Replay de un evento en el consumidor: el `eventId` es unico y permite deduplicar.

## Riesgos residuales y pendientes de plataforma

- WAF, mTLS entre gateway y API y reglas de red privada (Private Endpoint) no estan en este repositorio.
- El correo se guarda en claro en PostgreSQL (cifrado en reposo del servicio, no por columna). Si el negocio exige cifrado por columna se agrega con `ValueConverter` y clave en Key Vault.
- El proveedor de credit score no autentica la llamada de salida en este arquetipo: se anade segun el contrato del proveedor real.
