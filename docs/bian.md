# Perfil BIAN v14: Service Domain CurrentAccount
## Resumen
| Concepto | Valor |
|---|---|
| Service Domain (SD) | `CurrentAccount` |
| Control Record (CR) implementado | `CurrentAccountFacility` (agregado raiz) |
| Version y fuente fijadas | BIAN release 14.0.0, repositorio `bian-official/public`, commit `d8f05a0ed600c6574f3d3bcaba031997900c03d8` (archivo `contracts/bian/SOURCE`, con el sha256 de cada archivo) |
| Contratos | `contracts/bian/CurrentAccount.yaml` (OpenAPI 3.0) y `contracts/bian/asyncapi/CurrentAccount.yaml` (AsyncAPI 3.0), copiados sin modificar |
| Montaje | `/bian/v14` (la parte oficial de la ruta se compara sin este prefijo) |
Las rutas BIAN no forman parte del documento OpenAPI REST (`docs/openapi/openapi.v1.json`): su contrato es el YAML oficial. La autenticacion Entra ID, el rate limiting, la validacion y los errores RFC 7807 son los del entry point REST.
## Operaciones implementadas (Control Record CurrentAccountFacility)
| Operacion (operationId) | Metodo y ruta oficial | Caso de uso | Estado |
|---|---|---|---|
| `CurrentAccountFacility/Initiate` | `POST /CurrentAccount/Initiate` | `CreateAccountUseCase` | Implementada |
| `CurrentAccountFacility/Update` | `PUT /CurrentAccount/{currentaccountid}/Update` | `GetAccountUseCase` (version) + `PatchAccountUseCase` | Implementada (actualiza solo los campos presentes) |
| `CurrentAccountFacility/Control` | `PUT /CurrentAccount/{currentaccountid}/Control` | `GetAccountUseCase` (version) + `PatchAccountUseCase` | Implementada (cambia el estado) |
| `CurrentAccountFacility/Retrieve` | `GET /CurrentAccount/{currentaccountid}/Retrieve` | `GetAccountUseCase` | Implementada |
El contrato oficial responde `200` en las cuatro y no define `If-Match`: Update y Control leen la version actual y la usan para escribir (el ultimo en escribir gana, con la proteccion de version de los casos de uso). Las respuestas incluyen el `ETag`. `Idempotency-Key` no se admite en este perfil.
## Mapeo BIAN -> dominio
| Campo BIAN (nombre exacto) | Campo del dominio | Nota |
|---|---|---|
| `CurrentAccountNumber.Account` | `Account.Id` | Solo en respuestas; en las peticiones el id va en la ruta |
| `CurrentAccountNumber.Name` | `HolderName` | Obligatorio al iniciar |
| `CustomerReference.ItemInventoryType` | `Email` | BIAN no define el correo: el ejemplo usa la referencia del cliente para el contacto. Dato personal: se enmascara en respuestas |
| `AccountType.Currentaccounttypevalues` | `AccountType` | Texto libre del dominio; valores sugeridos del enum BIAN (`PersonalCurrentAccount`...) |
| `AccountCurrency` | (no se guarda) | Se valida como ISO 4217 si se envia. El agregado base no tiene moneda; no se devuelve |
| `AccountBalance.AssetHolding` | `Balance` | El esquema oficial de `Balance` no tiene campo de importe: el ejemplo lo transporta en `AssetHolding` (decimal con punto) |
| `AccountBalance.CreditDebitIndicator` | (fijo `CRDT`) | El saldo del dominio nunca es negativo |
| `AccountStatus.Accountstatustypevalues` | `Status` | `Enabled` = `ACTIVE`, `Disabled` = `INACTIVE`, `Pending` = `BLOCKED`. `Deleted` y `Proforma` se rechazan (400) |
Los errores de validacion usan la ruta BIAN del campo (por ejemplo `CurrentAccountNumber.Name`).
## Eventos (AsyncAPI)
| Evento de dominio | Tipo publicado (sin cambios) | Canal BIAN |
|---|---|---|
| `AccountOpened` | `ACCOUNT_CREATED` | `CurrentAccountFacility/Created` |
| `AccountUpdated` | `ACCOUNT_UPDATED` | `CurrentAccountFacility/Updated` |
| `AccountDeleted` | `ACCOUNT_DELETED` | `CurrentAccountFacility/Updated` (BIAN modela la baja como un cambio al estado `Deleted`) |
El ejemplo no publica en canales BIAN: `BianEventMapper` documenta y prueba el mapeo contra los canales oficiales.
## Business Queries (BQ) no implementadas
`AmountBlock`, `Booking`, `Charge`, `DebitandCredit`, `Deposit`, `Interest`, `IssuedDevice`, `Payment` y `Sweep`. Sus rutas (`/CurrentAccount/{id}/<BQ>/...`) existen en el YAML oficial pero este perfil no las expone: el test de contrato exige que las rutas expuestas sean **exactamente** las cuatro del CR.
## Pruebas de contrato (`tests/Pragma.Accounts.Tests/Profiles/Bian/`)
1. **Checksum** (FIN-O-002): el sha256 de los dos YAML coincide con `contracts/bian/SOURCE`.
2. **Rutas** (FIN-O-003): cada ruta expuesta, con su metodo y `operationId`, existe en el YAML oficial y no hay rutas extra.
3. **Esquemas**: cada propiedad de los DTO existe en el esquema oficial correspondiente (`InitiateCurrentAccountFacility`, `UpdateCurrentAccountFacility`, `ControlCurrentAccountFacility`, `RetrieveCurrentAccountFacility`, `AccountIdentification`, `ItemInventory`, `Currentaccounttypevalues`, `Accountstatustypevalues`, `Balance`).
4. **Eventos** (FIN-O-005): los canales del mapeo existen en el AsyncAPI oficial.
## Actualizar la fuente fijada
```bash
scripts/bian-fetch.sh <commit-sha-de-40-caracteres> [release]   # descarga y regenera contracts/bian/SOURCE con el sha256
dotnet test --solution Pragma.Accounts.slnx                       # BianContractTests revisa rutas, esquemas y canales
```
Revisar el diff de los YAML antes de aceptar la actualizacion: un cambio de version del SD es un cambio de contrato.
## Generacion con nombres BIAN
Con la plantilla `dotnet new` y `--bian true` se renombran en el dominio los namespaces de contexto (`CurrentAccount`), la carpeta del agregado, los eventos, el repositorio y los casos de uso; el agregado `Account` y sus value objects se renombran a `CurrentAccountFacility...` con el IDE (mapa y limites en `docs/profiles.md`). Sin plantilla, el ejemplo conserva los nombres del glosario (`Account`).
