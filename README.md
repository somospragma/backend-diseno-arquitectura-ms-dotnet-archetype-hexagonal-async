# Arquetipo .NET 10: API hexagonal async

## Descripcion

Microservicio de cuentas sobre .NET 10 (LTS) con arquitectura hexagonal, async/await y despliegue previsto en Azure. Para lecturas en streaming y eventos en vivo existe el arquetipo `dotnet-api-streams`.

Capacidades incluidas (cada adaptador es opcional y se puede borrar):

- API REST con Minimal APIs: GET, POST, PUT, PATCH, DELETE y el metodo QUERY (busqueda con body). Errores RFC 7807 con codigo de negocio estable.
- Identidad con Microsoft Entra ID (JWT Bearer), deny-by-default, rol `Accounts.Admin` y autorizacion por objeto (propietario por claim `oid`).
- PostgreSQL (EF Core + Npgsql): migraciones versionadas, baja logica, concurrencia optimista (`ETag`/`If-Match`), paginacion por cursor, indices por filtro, pool y timeouts configurados.
- Eventos con Transactional Outbox y Azure Service Bus (contrato versionado: JSON Schema y AsyncAPI).
- `Idempotency-Key` en POST, rate limiting, CORS explicito, cabeceras de seguridad con HSTS, feature flags.
- Cache en Azure Cache for Redis, cliente HTTP con resiliencia (timeouts, retry, circuit breaker, bulkhead) y propagacion del correlation id.
- Observabilidad con OpenTelemetry (Azure Monitor u OTLP), logs JSON con redaccion de datos sensibles y metricas de negocio.
- Secretos en Azure Key Vault (se activa solo con `KeyVault__Uri`).
- Modelo de dominio DDD tactico: contexto `Accounts`, agregado raiz `Account`, eventos de dominio registrados por el agregado, repositorio por agregado y value objects financieros (`CurrencyCode`, `MonetaryAmount`, `Iban`, `Bic`).
- Perfiles opcionales y borrables: BIAN v14, ISO 20022 (camt.053), consumidor de Service Bus y Cosmos DB, mas una plantilla `dotnet new`.

El arquetipo **no incluye despliegue** (ni IaC, ni pipelines de despliegue, ni manifests): eso lo define la plataforma. Si incluye CI de build, pruebas y seguridad.

## Estructura

```
src/
  domain/            Model (SharedKernel, Accounts/AccountAggregate, errores), Ports (Accounts/), UseCases (Accounts/), solo BCL
  infrastructure/
    driven-adapters/ Persistence (PostgreSQL, outbox, idempotencia), Cache (Redis), Messaging (Service Bus), CreditScore (HTTP)
                     y, como perfiles: Iso20022 (camt.053), Cosmos (Cosmos DB)
    entry-points/    Api (Minimal APIs, seguridad, OpenAPI) y, como perfiles: Api.Bian (BIAN v14), Consumer (worker de Service Bus)
    helpers/         Correlation id, cabeceras de seguridad, logs JSON, enmascaramiento
  application/       Raiz de composicion (Program.cs, Key Vault, despachador del outbox, observabilidad)
tests/
  Pragma.Accounts.Tests/   Unitarias, integracion (WebApplicationFactory y Testcontainers), arquitectura (ArchUnitNET), contratos, Pact
  load/                    Pruebas de carga con k6 y umbrales
docs/                      ADRs, runbooks, threat model, glosario, perfiles, OpenAPI, AsyncAPI, esquemas de eventos
contracts/                 Contratos oficiales fijados de los perfiles (bian/, iso20022/)
scripts/                   Validacion de Conventional Commits y nombres de rama, descarga de contratos BIAN
.template.config/          Plantilla dotnet new (pragma-dotnet-async)
```
## Modelo de dominio (DDD)
Un microservicio es un bounded context. Este es el contexto **Accounts** con un agregado raiz, **Account**.
| Contexto | Agregado raiz | Operaciones (casos de uso) | Eventos de dominio (tipo publicado) | Repositorio |
|---|---|---|---|---|
| `Accounts` | `Account` | `CreateAccountUseCase`, `GetAccountUseCase`, `ListAccountsUseCase`, `SearchAccountsUseCase`, `UpdateAccountUseCase`, `PatchAccountUseCase`, `DeleteAccountUseCase`, `GetCreditScoreUseCase` | `AccountOpened` (`ACCOUNT_CREATED`), `AccountUpdated` (`ACCOUNT_UPDATED`), `AccountDeleted` (`ACCOUNT_DELETED`) | `IAccountRepository` |
- **Organizacion**: `Domain.Model/Accounts/AccountAggregate/` (agregado, value objects y eventos), `Domain.Model/Accounts/` (tipos del contexto: `Caller`, `Page`, criterios), `Domain.Model/SharedKernel/` (bases DDD y value objects financieros), `Domain.Ports/Accounts/` y `Domain.UseCases/Accounts/`. Las excepciones y el catalogo de errores siguen en `Domain.Model/Exceptions/`.
- **Agregado**: `Account` hereda de `AggregateRoot<AccountId>`, no tiene setters publicos, se crea con `Open` y se rehidrata con `Restore`. Sus metodos de negocio (`Replace`, `Apply`, `Delete`) validan, cambian el estado y registran el evento. Los casos de uso guardan el agregado y entregan sus eventos al outbox en la misma transaccion.
- **Value objects**: `AccountId`, `EmailAddress`, `Money` y, en el shared kernel, `CurrencyCode` (ISO 4217), `MonetaryAmount`, `Iban` (ISO 13616) y `Bic` (ISO 9362).
- **Reglas verificadas por tests**: `DddArchitectureTests` (value objects inmutables, raices sin setters ni referencias a otras raices, repositorios solo de raices, contextos independientes, entidades internas encapsuladas) y `Properties/` (propiedades con FsCheck; ante un fallo imprime la semilla y el caso minimo, reproducible con `[Property(Replay = "...")]`).
- Decision completa: `docs/adr/0008-ddd-tactico.md`. Lenguaje ubicuo: `docs/glosario.md`.
## Perfiles opcionales
Cada perfil es un modulo aislado que el dominio nunca referencia y que se puede borrar. Lista exacta de archivos y pasos: `docs/profiles.md`.
| Perfil | Que agrega | Se activa con | Documentacion |
|---|---|---|---|
| BIAN v14 | Entry point `/bian/v14/CurrentAccount/...` (Initiate, Update, Control, Retrieve), contratos oficiales fijados por commit y sha256, test de contrato | Presente en el proyecto (se mapea al arrancar) | `docs/bian.md` |
| ISO 20022 | Adaptador camt.053 (saldo como estado de cuenta): camt.053.001.13 por defecto y camt.053.001.08 para clientes CBPR+ (`Iso20022__Camt053Version`), round trip por propiedades y validacion contra los XSD oficiales versionados con checksum | `services.AddIso20022BalanceStatements(configuration)` | `docs/profiles.md`, `contracts/iso20022/README.md` |
| Consumer | Worker de Azure Service Bus con deduplicacion (reserva, proyeccion y registro), reintentos al vencer el lock y dead-letter explicito | `Consumer__Enabled=true` | `docs/profiles.md` |
| Cosmos | Repositorio de cuentas en Azure Cosmos DB con `_etag` y borrado logico | `Persistence__Provider=Cosmos` | `docs/profiles.md` |
Para **quitar** un perfil se borran los archivos de su lista, las lineas marcadas `// profile:<nombre>` y su referencia en los `csproj` y en `Pragma.Accounts.slnx`. Para **generar** un proyecto solo con los perfiles necesarios se usa la plantilla (`dotnet new install ./` y `dotnet new pragma-dotnet-async -n Pragma.Orders --bian true --consumer true`).

## Variables de entorno

.NET traduce `__` a `:` (`ConnectionStrings__Accounts` es `ConnectionStrings:Accounts`). Esta tabla, `.env.example` y `appsettings.json` se mantienen en paridad y un test lo verifica. Sin `KeyVault__Uri` los secretos se toman de variables de entorno o de `dotnet user-secrets`; con ella, de Key Vault (el nombre del secreto usa `--` en lugar de `:`).

| Variable | Defecto | Descripcion |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | Production | Entorno: Development, Staging o Production. Carga `appsettings.{entorno}.json`. |
| `ASPNETCORE_HTTP_PORTS` | 8080 | Puerto HTTP de Kestrel (el TLS lo termina la plataforma). |
| `KeyVault__Uri` | (vacio) | URI de Azure Key Vault. Si esta definida, los secretos se leen de ahi con identidad administrada; vacia usa variables de entorno. |
| `ConnectionStrings__Accounts` | (obligatoria) | Cadena de Azure Database for PostgreSQL. Con credenciales va en Key Vault (`ConnectionStrings--Accounts`). |
| `Persistence__MaxPoolSize` | 50 | Tamano maximo del pool de conexiones de Npgsql por instancia (bulkhead de la base de datos). |
| `Persistence__MinPoolSize` | 5 | Conexiones minimas mantenidas en el pool. |
| `Persistence__CommandTimeoutSeconds` | 30 | Timeout de comando de Npgsql en segundos. |
| `Persistence__ConnectionTimeoutSeconds` | 15 | Segundos para obtener una conexion. |
| `Persistence__MaxRetryCount` | 3 | Reintentos de fallos transitorios (EnableRetryOnFailure). |
| `Persistence__DbContextPoolSize` | 128 | Tamano del pool de DbContext. |
| `Persistence__MigrateOnStartup` | false | Aplica migraciones al arrancar. Solo se respeta en Development. |
| `Persistence__IdempotencyTtl` | 1.00:00:00 | Vigencia de una `Idempotency-Key`. |
| `Persistence__Provider` | Postgres | Repositorio de cuentas: `Postgres` o `Cosmos` (perfil `cosmos`; el outbox y la idempotencia siguen en PostgreSQL). |
| `Cosmos__Endpoint` | (vacio) | Endpoint de la cuenta de Azure Cosmos DB. Solo con `Persistence__Provider=Cosmos`; autentica con identidad administrada. |
| `Cosmos__DatabaseName` | (vacio) | Base de datos de Cosmos DB. |
| `Cosmos__ContainerName` | accounts | Contenedor de Cosmos DB (clave de particion `/id`). |
| `Iso20022__Camt053Version` | 13 | Version del mensaje camt.053.001 del perfil `iso20022`: `13` (por defecto) o `08` (clientes CBPR+). Cualquier otro valor detiene el arranque. |
| `Consumer__Enabled` | false | Activa el worker consumidor de Service Bus (perfil `consumer`). |
| `Consumer__QueueName` | (vacio) | Cola que lee el consumidor. Obligatoria si esta activo. |
| `Consumer__FullyQualifiedNamespace` | (vacio) | Host del namespace de Service Bus del consumidor (identidad administrada). Definir este o `Consumer__ConnectionString`. |
| `Consumer__ConnectionString` | (vacio) | Cadena de conexion del consumidor, solo para el emulador local. Nunca se versiona. |
| `Consumer__MaxConcurrentCalls` | 4 | Mensajes procesados en paralelo. |
| `Consumer__MaxDeliveryCount` | 5 | Entregas tras las cuales un mensaje que falla pasa a dead-letter de forma explicita. Cada reintento llega al vencer el lock. |
| `Consumer__ReservationLease` | 00:02:00 | Tiempo que un mensaje queda reservado por la instancia que lo procesa; si esta cae, una reentrega posterior lo retoma. Mayor que la proyeccion mas lenta y menor que duracion del lock x (`Consumer__MaxDeliveryCount` - 1). |
| `ConnectionStrings__Redis` | (obligatoria) | Cadena de Azure Cache for Redis. Secreto Key Vault `ConnectionStrings--Redis`. |
| `Cache__Ttl` | 00:05:00 | Vida de cada entrada de cache. |
| `Cache__ConnectTimeoutMs` | 3000 | Timeout de conexion a Redis (ms). |
| `Cache__SyncTimeoutMs` | 1000 | Timeout de operaciones sincronas de Redis (ms). |
| `Cache__AsyncTimeoutMs` | 1000 | Timeout de operaciones asincronas de Redis (ms). |
| `Messaging__ServiceBus__FullyQualifiedNamespace` | (vacio) | Host del namespace de Service Bus (`ns.servicebus.windows.net`). Autentica con identidad administrada. Definir este o `ConnectionString`. |
| `Messaging__ServiceBus__ConnectionString` | (vacio) | Cadena de conexion, solo para el emulador local. Nunca se versiona. |
| `Messaging__ServiceBus__QueueName` | account-events | Cola que recibe los eventos. |
| `Messaging__ServiceBus__MaxRetries` | 3 | Reintentos del SDK por envio. |
| `Messaging__ServiceBus__TryTimeout` | 00:00:30 | Timeout de cada intento de envio. |
| `Outbox__DispatcherEnabled` | true | Ejecuta el despachador del outbox en este proceso. |
| `Outbox__PollInterval` | 00:00:02 | Pausa entre sondeos de la tabla outbox. |
| `Outbox__BatchSize` | 50 | Entradas por ciclo. |
| `Outbox__MaxAttempts` | 8 | Intentos antes de marcar la entrada como `DEAD`. |
| `Outbox__BaseDelay` | 00:00:05 | Primer retraso de reintento (se duplica en cada intento). |
| `Outbox__MaxDelay` | 00:15:00 | Tope del retraso de reintento. |
| `CreditScore__BaseUrl` | (obligatoria) | URL base del proveedor de credit score. No tiene valor por defecto. |
| `CreditScore__Timeout` | 00:00:02 | Timeout de cada intento HTTP. |
| `CreditScore__TotalTimeout` | 00:00:10 | Timeout total de la llamada, reintentos incluidos. |
| `CreditScore__MaxConcurrentRequests` | 50 | Bulkhead: llamadas simultaneas maximas al proveedor. |
| `CreditScore__QueueLimit` | 10 | Llamadas que pueden esperar un hueco del bulkhead. |
| `AzureAd__Instance` | https://login.microsoftonline.com/ | Autoridad de Microsoft Entra ID. |
| `AzureAd__TenantId` | (obligatoria) | Directory (tenant) id. |
| `AzureAd__ClientId` | (obligatoria) | Application (client) id del registro de la API; es la audiencia esperada. |
| `AzureAd__Audience` | (vacio) | Audiencia adicional aceptada (por defecto el client id y `api://client-id`). |
| `Cors__AllowedOrigins__0` | (vacio) | Origen CORS permitido. Una variable por origen (`__0`, `__1`...). Nunca `*`. |
| `RateLimiting__PermitLimit` | 100 | Peticiones por ventana y por llamador. |
| `RateLimiting__WindowSeconds` | 60 | Largo de la ventana en segundos. |
| `OpenApi__Enabled` | false | Publica `/openapi/v1.json` y Swagger UI en `/swagger`. |
| `FeatureManagement__AccountSearch` | true | Feature flag del metodo QUERY de busqueda. |
| `FeatureManagement__CreditScore` | true | Feature flag del endpoint de credit score. |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | (vacio) | Activa el exportador de Azure Monitor / Application Insights. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | (vacio) | Activa el exportador OTLP (colector OpenTelemetry). |
| `OTEL_SERVICE_NAME` | pragma-accounts | Nombre del servicio en telemetria. |

Perfiles: `appsettings.json` (base, sin hosts por defecto), `appsettings.Development.json` (localhost), `appsettings.Staging.json` y `appsettings.Production.json`. La configuracion se valida al arrancar (`ValidateOnStart`): si falta o es invalida el servicio no inicia.

## Comandos

```bash
dotnet restore Pragma.Accounts.slnx
dotnet build Pragma.Accounts.slnx -c Release                       # warnings como errores, analizadores y NuGetAudit
dotnet test --solution Pragma.Accounts.slnx -c Release --coverlet  # pruebas y gate de cobertura (90 %)
python3 scripts/check-domain-coverage.py                           # cobertura minima del dominio (90 %)
dotnet format Pragma.Accounts.slnx --verify-no-changes             # estilo
dotnet tool restore && (cd tests/Pragma.Accounts.Tests && dotnet stryker)   # mutation testing (60 %)
docker build -t pragma-accounts .
```

Las pruebas de integracion con Testcontainers (PostgreSQL 17 y Redis 7, namespace `Integration`) necesitan Docker; sin Docker se omiten (no fallan) con `SKIP_CONTAINER_TESTS=true` (tambien `1`): los fixtures ni siquiera arrancan Docker. Las pruebas Pact del cliente de credit score escriben el contrato consumidor en `docs/pacts/` para que el proveedor lo verifique.

Contratos: `UPDATE_CONTRACTS=1 dotnet test --solution Pragma.Accounts.slnx` regenera `docs/openapi/openapi.v1.json` y `docs/schemas/account-event.v1.schema.json` (revisar el diff, ver `docs/api-compatibility.md`).

Migraciones EF Core:

```bash
dotnet tool restore
dotnet ef migrations add <Nombre> --project src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence --output-dir Migrations
dotnet ef migrations bundle --project src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence --self-contained -o efbundle
./efbundle --connection "<cadena>"            # aplica las migraciones pendientes (lo que hace el pipeline)
```

Ejecucion local: `ASPNETCORE_ENVIRONMENT=Development` aplica las migraciones al arrancar. Configurar `AzureAd__TenantId`, `AzureAd__ClientId` y un Service Bus (emulador con `Messaging__ServiceBus__ConnectionString`) con `dotnet user-secrets` o `.env`.

Conventional Commits y ramas: `git config core.hooksPath .husky` activa los hooks; el workflow `conventions.yml` valida lo mismo en cada PR (`scripts/check-conventions.sh`).

## Endpoints

Todos exigen `Authorization: Bearer <token de Entra ID>`, salvo `/health/*`.

| Metodo | Ruta | Descripcion | Notas |
|---|---|---|---|
| GET | `/api/v1/accounts?limit=20&cursor=` | Listado paginado (por cursor) | El llamador solo ve sus cuentas; el administrador ve todas |
| GET | `/api/v1/accounts/{id}` | Detalle | Devuelve `ETag` |
| POST | `/api/v1/accounts` | Crear | Acepta `Idempotency-Key`; devuelve `201`, `Location` y `ETag` |
| PUT | `/api/v1/accounts/{id}` | Reemplazar | Exige `If-Match` (412 / 428) |
| PATCH | `/api/v1/accounts/{id}` | Actualizacion parcial | Exige `If-Match` (412 / 428) |
| DELETE | `/api/v1/accounts/{id}` | Baja logica | Solo rol `Accounts.Admin`; `If-Match` opcional |
| QUERY | `/api/v1/accounts/search` | Busqueda con body | Feature flag `AccountSearch` |
| GET | `/api/v1/accounts/{id}/credit-score` | Puntaje crediticio | Feature flag `CreditScore` |
| GET | `/health/live`, `/health/ready` | Liveness y readiness (PostgreSQL, Redis, Service Bus) | Anonimos |
| GET | `/openapi/v1.json`, `/swagger` | Contrato y UI | Solo con `OpenApi__Enabled=true` |

Errores: `application/problem+json` con `code` estable (`ACC-404-001`, `ACC-412-001`...), `correlationId` y `traceId`.

## Seguridad

- Autenticacion y autorizacion: ver `docs/adr/0003-autenticacion-microsoft-entra-id.md`. App Role `Accounts.Admin` para operaciones privilegiadas.
- Modelo de amenazas (STRIDE): `docs/threat-model.md`. Datos sensibles: `docs/sensitive-data-catalog.md` (el correo se enmascara en respuestas y los logs se filtran).
- Secretos solo en Key Vault o variables de entorno; `gitleaks`, Trivy, CodeQL, Dependabot y SBOM en CI.
- Imagen distroless (`chiseled`), usuario no-root, versiones fijadas.

## Notas operativas

- Runbooks: `docs/runbooks/` (dependencia caida, eventos muertos del outbox, rotacion de secretos, rollback, incidentes).
- El outbox entrega al menos una vez; el `MessageId` del mensaje es el id del evento y la cola debe tener la deteccion de duplicados activada. Alarmar `outbox.dead_lettered > 0`.
- Metricas de negocio y saturacion (OpenTelemetry): `accounts.created`, `accounts.updated`, `accounts.deleted`, `outbox.*`, `idempotency.replays`, runtime y pool de Npgsql.
- `MaxPoolSize` x numero de replicas no debe superar `max_connections` de PostgreSQL.
- La retencion/purga de filas borradas logicamente y de entradas `SENT` del outbox la define la plataforma (ver runbook `dlq-outbox.md`).
- Si se borra el adaptador de mensajeria, desactivar tambien el outbox (`Outbox__DispatcherEnabled=false`) y quitar su publicador (ver ADR 0002).

## Documentacion

- Decisiones: `docs/adr/` (indice en `docs/adr/README.md`).
- Lenguaje ubicuo: `docs/glosario.md`. Perfiles: `docs/profiles.md` y `docs/bian.md`.
- Contratos: `docs/openapi/openapi.v1.json`, `docs/pacts/` (Pact del proveedor de credit score), `docs/schemas/account-event.v1.schema.json`, `docs/asyncapi.yaml`, politica en `docs/api-compatibility.md`.
- Pruebas de carga: `tests/load/README.md`.
