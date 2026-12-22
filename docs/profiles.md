# Perfiles opcionales
El arquetipo base no depende de ningun perfil. Cada perfil es un modulo aislado y borrable. Los cuatro estan **activos** en el repositorio del arquetipo (para que compilen y se prueben) y se excluyen al generar un proyecto con la plantilla `dotnet new` (ver mas abajo).
| Perfil | Parametro de la plantilla | Que agrega |
|---|---|---|
| `bian` | `--bian` | Entry point BIAN v14 (Service Domain CurrentAccount) y contratos oficiales fijados |
| `iso20022` | `--iso20022` | Adaptador ISO 20022 camt.053 (saldo como estado de cuenta): camt.053.001.13 por defecto, camt.053.001.08 opcional |
| `consumer` | `--consumer` | Worker consumidor de Azure Service Bus |
| `cosmos` | `--cosmos` | Repositorio de cuentas sobre Azure Cosmos DB |
Las lineas de composicion de cada perfil estan marcadas con el comentario `// profile:<nombre>` y rodeadas de `//#if (<nombre>)` ... `//#endif` (comentarios para el motor de plantillas: en el repositorio compilan como codigo normal).
## Archivos de cada perfil
### bian
- Proyecto `src/infrastructure/entry-points/Pragma.Accounts.Infrastructure.Api.Bian/` (`BianContracts.cs`, `BianMapper.cs`, `BianCurrentAccountEndpoints.cs`).
- Contratos `contracts/bian/CurrentAccount.yaml`, `contracts/bian/asyncapi/CurrentAccount.yaml`, `contracts/bian/SOURCE`; script `scripts/bian-fetch.sh`; documento `docs/bian.md`.
- Tests `tests/Pragma.Accounts.Tests/Profiles/Bian/` (contrato y endpoints).
- Composicion: referencia en `Pragma.Accounts.Application.csproj`, `app.MapBianCurrentAccountEndpoints()` y su `using` en `Program.cs`, `InternalsVisibleTo` hacia el proyecto en `Pragma.Accounts.Infrastructure.Api.csproj`, referencia en el csproj de tests, entrada en `Pragma.Accounts.slnx`.
### iso20022
- Proyecto `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Iso20022/` (`Camt053Schema.cs`, `Camt053Mapper.cs`, `Camt053XsdValidator.cs`, `Iso20022Options.cs`, `Iso20022BalanceStatementGateway.cs`).
- Dominio (se queda al borrar el perfil; no depende del adaptador): `BalanceStatement` (`Domain.Model/Accounts/BalanceStatement.cs`) y el puerto `IBalanceStatementGateway` (`Domain.Ports/Accounts/IBalanceStatementGateway.cs`). Se pueden borrar tambien si ningun caso de uso los usa.
- Contratos `contracts/iso20022/` (`README.md`, `SOURCE` con los sha256, `camt.053.001.13.xsd` y `camt.053.001.08.xsd`, versionados).
- Tests `tests/Pragma.Accounts.Tests/Profiles/Iso20022/Camt053Tests.cs`.
- Composicion: `services.AddIso20022BalanceStatements(configuration)` y su `using` en `ServiceRegistration.cs`, referencia en `Pragma.Accounts.Application.csproj`, csproj de tests y `.slnx`.
### consumer
- Proyecto `src/infrastructure/entry-points/Pragma.Accounts.Infrastructure.Consumer/` (`ConsumerOptions.cs`, `AccountEventMessageProcessor.cs`, `ServiceBusConsumerService.cs`, `LogOnlyAccountProjectionStore.cs`, `ConsumerServiceCollectionExtensions.cs`).
- Dominio: `HandleAccountEventUseCase`, los puertos `IProcessedMessageStore` e `IAccountProjectionStore` y `IncomingAccountEvent`. La implementacion de `IProcessedMessageStore` es `EfProcessedMessageStore` en el adaptador de persistencia: reutiliza la tabla `idempotency_keys` (propietario fijo `consumer`, clave = `MessageId`), sin cambio de esquema.
- Orden de la deduplicacion: reservar, proyectar, registrar como procesado y completar. Nunca se marca antes de procesar: una caida entre ambos pasos haria que la reentrega se tratara como duplicado y el evento se perderia. La reserva (fila sin `status_code`) vence tras `Consumer:ReservationLease`; mientras tanto una reentrega no se completa ni se abandona, vuelve al vencer el lock. La proyeccion debe tolerar repetirse (caida despues de proyectar y antes de registrar).
- Liquidacion: abandonar reentrega de inmediato; no liquidar reentrega al vencer el lock.

| Caso | Liquidacion |
|---|---|
| Procesado o ya procesado | Completar |
| Reservado por otra entrega | Ninguna |
| Mensaje ilegible, no soportado o rechazado por una regla | Dead-letter `InvalidMessage` |
| Conflicto de concurrencia o apagado | Abandonar |
| Fallo de una dependencia | Ninguna (se libera la reserva) |
| Fallo en la entrega `Consumer:MaxDeliveryCount` | Dead-letter `MaxDeliveryCountExceeded` |

- Plazos: un mensaje aguanta una caida de aproximadamente duracion del lock x (`MaxDeliveryCount` - 1); con el lock por defecto de Service Bus (1 minuto) y 5 entregas son unos 4 minutos. `ReservationLease` (2 minutos) debe ser menor que ese plazo, para que tras la caida de una instancia todavia llegue una entrega que retome la reserva. El maximo de entregas de la entidad no debe ser menor que `MaxDeliveryCount`. Si se cambia la duracion del lock, revisar los tres valores juntos.
- Tests `tests/Pragma.Accounts.Tests/Profiles/Consumer/`.
- Configuracion `Consumer__*` (`appsettings.json`, `.env.example`, README).
- Composicion: `services.AddAccountEventConsumer(configuration)` en `ServiceRegistration.cs`, referencia en el `.csproj` de la aplicacion, csproj de tests y `.slnx`. El meter `Pragma.Accounts.Consumer` se registra siempre en la observabilidad (es solo un nombre).
### cosmos
- Proyecto `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Cosmos/` (`CosmosAccountRepository.cs`, `CosmosAccountDocumentStore.cs`, `CosmosQueryBuilder.cs`, `AccountDocument.cs`, `CosmosServiceCollectionExtensions.cs`).
- Configuracion `Persistence__Provider` y `Cosmos__*`.
- Tests `tests/Pragma.Accounts.Tests/Profiles/Cosmos/`.
- Composicion: `services.AddCosmosAccountRepository(configuration)` en `ServiceRegistration.cs`, referencia en el `.csproj` de la aplicacion, csproj de tests y `.slnx`.
## Activar o borrar un perfil (sin plantilla)
Para **borrar**: eliminar los archivos de la lista, quitar las lineas marcadas `// profile:<nombre>` (y su bloque `//#if`), la referencia en los csproj, la entrada del `.slnx` y los tests del perfil. Despues regenerar los lockfiles. `ProfileArchitectureTests` descubre los ensamblados por nombre, asi que sigue compilando.
Para **activar** un perfil ya presente: Bian no requiere configuracion (las rutas `/bian/v14/...` se montan solas); ISO 20022 usa `Iso20022__Camt053Version` (`13` por defecto, `08` para clientes CBPR+; otro valor detiene el arranque); el consumidor se activa con `Consumer__Enabled=true`; Cosmos con `Persistence__Provider=Cosmos` mas `Cosmos__Endpoint` y `Cosmos__DatabaseName`.
## Plantilla `dotnet new`
`.template.config/template.json` define `Pragma.Archetype.DotnetAsync` (`pragma-dotnet-async`) con los parametros booleanos `bian`, `iso20022`, `consumer` y `cosmos` (por defecto `false`).
```bash
dotnet new install ./                                      # desde la raiz del arquetipo
dotnet new pragma-dotnet-async -n Pragma.Orders            # base, sin perfiles
dotnet new pragma-dotnet-async -n Pragma.Orders --bian true --iso20022 true --consumer true --cosmos true
dotnet new uninstall <ruta-del-arquetipo>
```
- `sourceName` es `Pragma.Accounts`: se renombran namespaces, proyectos, carpetas y el `.slnx`.
- Con un parametro en `false` se excluyen los proyectos, los contratos y los tests del perfil (`sources.modifiers`) y se quitan los bloques `//#if (<nombre>)`, `<!--#if (<nombre>) -->` de los `csproj` y del `.slnx`.
- Con `--bian true` se renombran en el **dominio** los namespaces de contexto, la carpeta del agregado, los eventos, el puerto de repositorio y los casos de uso (simbolos `switch` del `template.json`, ver el mapa y sus limites). No se tocan la API REST, la persistencia ni los eventos publicados (los codigos `ACCOUNT_*` y las columnas no cambian). El agregado `Account` y sus value objects se renombran a mano.
- Empaquetado: `Pragma.Archetypes.Templates.csproj` (`PackageType Template`): `dotnet pack Pragma.Archetypes.Templates.csproj -c Release`.
- CI: el job `template` de `.github/workflows/ci.yml` instala la plantilla, genera la variante con todo en `false` y la de todo en `true`, y las compila y prueba.
### Mapa de renombre BIAN (opcion A)
| Base (glosario) | Perfil BIAN (service domain) | Como |
|---|---|---|
| Namespaces `...Model.Accounts`, `...Ports.Accounts`, `...UseCases.Accounts` | `...Model.CurrentAccount`, `...Ports.CurrentAccount`, `...UseCases.CurrentAccount` | Plantilla |
| `AccountAggregate` (carpeta y namespace) | `CurrentAccountFacilityAggregate` | Plantilla |
| `AccountOpened`, `AccountUpdated`, `AccountDeleted` | `CurrentAccountFacilityInitiated`, `CurrentAccountFacilityUpdated`, `CurrentAccountFacilityDeleted` | Plantilla |
| `IAccountRepository` | `ICurrentAccountFacilityRepository` | Plantilla |
| `CreateAccountUseCase`, `UpdateAccountUseCase`, `PatchAccountUseCase`, `GetAccountUseCase` | `InitiateCurrentAccountFacilityUseCase`, `UpdateCurrentAccountFacilityUseCase`, `ControlCurrentAccountFacilityUseCase`, `RetrieveCurrentAccountFacilityUseCase` | Plantilla |
| `Account` (agregado), `AccountId`, `AccountStatus`, `AccountStatusCodes` | `CurrentAccountFacility`, `CurrentAccountFacilityId`, `CurrentAccountFacilityStatus`, `CurrentAccountFacilityStatusCodes` | **Manual** (rename del IDE) |
Limitaciones del renombre por plantilla: el motor reemplaza texto literal, no entiende C#. Solo se reemplazan los tokens que no aparecen dentro de otros identificadores. `Account`, `AccountId` y `AccountStatus` son subcadenas de `AccountsDbContext`, `AccountEndpoints`, `AccountRequest`, `AccountIdentificationDto`, etc.: reemplazarlas por texto corromperia esos nombres, por eso el renombre del agregado y de sus value objects se hace con "Rename symbol" del IDE (o `dotnet format`/Roslyn) sobre la variante generada. Tampoco se renombran las carpetas de contexto (`Accounts/`), la tabla `accounts`, las rutas REST `/api/v1/accounts`, los codigos de evento `ACCOUNT_*` ni los mensajes de error: son contratos con otros sistemas (IDE0130, namespace distinto de la carpeta, es solo una sugerencia). `PatchAccountUseCase` pasa a `Control...` porque en BIAN su operacion es `Control` (cambio de estado). Si una variante no compila por una colision de nombres, el job `template` de CI la detecta.
## Lockfiles (`packages.lock.json`)
`Directory.Build.props` activa `RestorePackagesWithLockFile` y, con `CI=true`, `RestoreLockedMode`. Los proyectos nuevos de los perfiles no tienen lockfile todavia: sus csproj declaran `<RestoreLockedMode>false</RestoreLockedMode>` (igual que `Pragma.Accounts.Application` y `Pragma.Accounts.Tests`, cuyas dependencias cambiaron). Para volver al modo bloqueado:
```bash
dotnet restore Pragma.Accounts.slnx --force-evaluate    # regenera los packages.lock.json
git add '**/packages.lock.json'                          # commitearlos
# y borrar las lineas <RestoreLockedMode>false</RestoreLockedMode> de los csproj de los perfiles, de la aplicacion y de los tests
```
## Perfil Cosmos: limites conocidos
- Clave de particion `/id` (cada operacion del agregado es una operacion puntual de una sola particion). Si la mayoria de las lecturas son "mis cuentas", usar `/ownerId` y ajustar `AccountDocument.PartitionKeyPath`; la busqueda por id pasaria a ser entre particiones.
- Concurrencia optimista doble: la `Revision` esperada debe coincidir con la version del documento y el reemplazo envia `IfMatchEtag` (HTTP 412 = `ConcurrencyException`).
- Baja logica: el documento queda con `deletedAt` y se filtra en todas las consultas.
- Paginacion: keyset por `id` (`c.id > @afterId ... ORDER BY c.id`), el mismo cursor opaco que PostgreSQL; no se expone el continuation token de Cosmos.
- **Brecha MSG-BP-005**: con `Persistence__Provider=Cosmos` el outbox, la idempotencia y la unidad de trabajo siguen en PostgreSQL. La escritura del agregado (Cosmos) y la del evento (PostgreSQL) no son atomicas: si el commit de PostgreSQL falla despues de guardar en Cosmos, el cambio queda sin evento. Para produccion: mover el outbox al mismo contenedor de Cosmos (transactional batch en la misma particion) o publicar desde el change feed.
## Perfil ISO 20022: etapas
- **Version**: `Iso20022:Camt053Version` (`Iso20022__Camt053Version`) = `13` (camt.053.001.13, por defecto) o `08` (camt.053.001.08, clientes CBPR+). Se valida al arrancar (`ValidateDataAnnotations` + `ValidateOnStart`): cualquier otro valor impide iniciar la aplicacion. Un solo `Camt053Mapper` parametrizado por `Camt053Schema` (el namespace `urn:iso:std:iso:20022:tech:xsd:camt.053.001.<ver>`); los campos del subconjunto son estructuralmente iguales en las dos versiones, solo cambia el namespace.
- **Etapa 1 (actual)**: mapeo con LINQ to XML sobre el subconjunto minimo: `GrpHdr/MsgId`, `GrpHdr/CreDtTm`, `Stmt/Id`, `Stmt/Acct/Id/IBAN`, `Stmt/Bal` con `Tp/CdOrPrtry/Cd = CLBD`, `Amt@Ccy`, `CdtDbtInd = CRDT` y `Dt/Dt`. Solo saldos acreedores (el saldo del agregado no es negativo). Obligatorios segun el XSD: `GrpHdr(MsgId, CreDtTm)`, `Stmt(Id, Acct, Bal+)`, `Bal(Tp, Amt, CdtDbtInd, Dt)`. En v13 `Stmt/Acct/Id` es opcional, pero el adaptador lo sigue emitiendo.
- **Etapa 2**: clases generadas desde el XSD oficial (`XmlSchemaClassGenerator`) para cubrir el mensaje completo y reemplazar el mapeo manual; el contrato `IBalanceStatementGateway` no cambia.
- **XSD oficiales versionados**: `contracts/iso20022/camt.053.001.13.xsd` y `camt.053.001.08.xsd`, con su sha256 en `contracts/iso20022/SOURCE`. `Camt053XsdValidator` carga el XSD de la version configurada (el repositorio se ubica con `RepoPaths`, no se copia al output). Los tests validan el XML generado contra las dos versiones, rechazan un mensaje sin `MsgId`, una moneda invalida y el namespace de la otra version, y comprueban el checksum. El test de validacion se **omite** solo si el archivo XSD falta (`XSD oficial no presente`); nunca se reporta como aprobado. Para actualizar un XSD: `contracts/iso20022/README.md`.
- El modelo base no tiene IBAN ni moneda por cuenta, por eso ningun caso de uso emite el estado todavia: el puerto y el adaptador estan listos para cuando el agregado los tenga.
