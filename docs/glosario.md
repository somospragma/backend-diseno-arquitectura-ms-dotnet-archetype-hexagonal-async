# Glosario (lenguaje ubicuo)

Los terminos de esta tabla se usan tal cual en tipos, namespaces, rutas, eventos y documentacion. Si cambia un termino, se cambia aqui y en el codigo en el mismo PR.

| Termino | Definicion | Donde aparece |
|---|---|---|
| Account (cuenta) | Agregado raiz del dominio: cuenta bancaria con titular, correo, tipo, saldo y estado. Sus invariantes viven en la propia clase. | `Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Account` |
| AccountId | Identificador de la cuenta (UUID v7, ordenable por tiempo). Value object. | `AccountId` |
| EmailAddress | Correo del titular. Value object validado. Dato personal (PII). | `EmailAddress` |
| Money (saldo) | Importe no negativo con maximo cuatro decimales. Value object. | `Money` |
| AccountStatus (estado) | `ACTIVE`, `INACTIVE` o `BLOCKED`. | `AccountStatus`, `AccountStatusCodes` |
| Holder (titular) | Persona a nombre de quien esta la cuenta (`HolderName`). | `Account.HolderName` |
| Owner (propietario) | Identidad (claim `oid` de Microsoft Entra ID) que creo la cuenta. Define quien puede verla y modificarla. | `Account.OwnerId`, `Caller.Id` |
| Caller (llamador) | Identidad autenticada que hace la peticion: `Id` (oid) y `IsAdmin` (rol `Accounts.Admin`). | `Caller` |
| Administrator (administrador) | Llamador con el App Role `Accounts.Admin`. Puede leer cualquier cuenta y es el unico que puede eliminar. | `Roles.Admin`, politica `AccountsAdmin` |
| Soft delete (baja logica) | Eliminar marca `DeletedAt`; la fila se conserva y deja de ser visible en toda consulta. | `Account.DeletedAt`, filtro global de EF |
| Revision / ETag | Token opaco de concurrencia optimista que acompaña a la cuenta sin ser parte de ella. Se expone como `ETag` y se exige como `If-Match` en PUT y PATCH. | `Revision`, `Versioned<Account>`, `ETags` |
| Cursor | Marca opaca de paginacion por keyset: el ultimo `id` de la pagina anterior en base64url. | `Cursor`, `PageResponse.NextCursor` |
| Domain event (evento de dominio) | Hecho ocurrido sobre una cuenta: `ACCOUNT_CREATED`, `ACCOUNT_UPDATED`, `ACCOUNT_DELETED`. Contrato versionado (`schemaVersion`). | `AccountOpened`, `AccountUpdated`, `AccountDeleted`, `docs/schemas` |
| Outbox | Tabla `outbox_messages` donde se guarda el evento en la misma transaccion que la cuenta. | `OutboxEventPublisher` |
| Dispatcher (despachador) | `BackgroundService` que lee el outbox y envia a Service Bus con reintentos. | `OutboxDispatcherService`, `DispatchOutboxUseCase` |
| Dead letter (evento muerto) | Entrada del outbox que agoto sus intentos (`status = DEAD`). Se reprocesa a mano segun el runbook. | `docs/runbooks/dlq-outbox.md` |
| Idempotency-Key | Cabecera de POST que permite reintentar una creacion sin duplicarla. | `IdempotencyFilter`, `idempotency_keys` |
| Port (puerto) | Interfaz del dominio que describe una dependencia externa (`I...Repository`, `I...Gateway`, `I...Store`, `I...Broker`). | `Pragma.Accounts.Domain.Ports.Accounts` |
| Driven adapter (adaptador de salida) | Implementacion de un puerto contra una tecnologia: PostgreSQL, Redis, Service Bus, HTTP. Opcional y borrable. | `src/infrastructure/driven-adapters` |
| Entry point (punto de entrada) | Adaptador que recibe trafico: la API REST. | `src/infrastructure/entry-points` |
| Use case (caso de uso) | Operacion de negocio que orquesta el dominio a traves de puertos. Nunca llama a otro caso de uso. | `*UseCase` |
| Credit score (puntaje crediticio) | Calificacion de una cuenta obtenida de un proveedor externo. | `CreditScore`, `ICreditScoreGateway` |
| Sensitive data (dato sensible) | Propiedad marcada con `[Sensitive]`; se enmascara en respuestas y logs. | `SensitiveAttribute`, `docs/sensitive-data-catalog.md` |
| Correlation id | Identificador `X-Correlation-Id` que viaja en logs, respuestas, llamadas salientes y eventos. | `CorrelationIdMiddleware` |
| Problem details | Formato RFC 7807 de los errores, con el codigo de negocio en `code`. | `DomainExceptionHandler`, `ErrorCatalog` |
| Bounded context Accounts | Limite del modelo de este microservicio: un microservicio es un contexto. El dominio se organiza por contexto y luego por agregado. | `Accounts/` en Model, Ports y UseCases |
| AggregateRoot | Raiz del agregado: unica puerta de entrada para cambiarlo; registra los eventos de dominio. | `AggregateRoot<TId>`, `Account` |
| Entity | Objeto con identidad cuya igualdad es por identidad, no por estado. | `Entity<TId>` |
| Domain event (`AccountOpened`...) | Hecho que el agregado registra al cambiar (`AccountOpened`, `AccountUpdated`, `AccountDeleted`). Se entrega al outbox en la misma transaccion. | `IDomainEvent`, `DomainEvent`, `Account.DomainEvents` |
| Repository (repositorio) | Puerto que guarda y recupera un agregado raiz completo. Uno por agregado. | `IAccountRepository` |
| Shared kernel | Codigo del dominio compartido por todos los contextos: bases DDD, value objects financieros y marcador de value object. | `Domain.Model/SharedKernel/` |
| CurrencyCode | Moneda ISO 4217 de una lista cerrada, con sus decimales (minor units). Value object. | `CurrencyCode` |
| MonetaryAmount | Importe no negativo con la escala de su moneda. Value object. | `MonetaryAmount` |
| Iban | Numero de cuenta internacional ISO 13616 normalizado y verificado con mod 97. Value object. | `Iban` |
| Bic | Codigo de identificacion bancaria ISO 9362 (8 u 11 caracteres). Value object. | `Bic` |
| Perfil ISO 20022 | Adaptador opcional (capa anticorrupcion) que emite el saldo como camt.053.001.13 (por defecto) o camt.053.001.08 (clientes CBPR+), segun `Iso20022:Camt053Version`. | `Pragma.Accounts.Infrastructure.Iso20022` |
| Perfil (profile) | Modulo opcional y borrable (BIAN, ISO 20022, consumidor, Cosmos). Ver `docs/profiles.md`. | `docs/profiles.md` |
