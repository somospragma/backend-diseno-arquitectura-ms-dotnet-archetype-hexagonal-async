# Registro de decisiones de arquitectura (ADR)

Formato MADR simplificado. Un ADR nuevo se numera de forma consecutiva y no se reescribe: si una decision cambia, se crea otro ADR que la reemplaza y se marca el anterior como `Reemplazado`.

| ADR | Titulo | Estado |
|---|---|---|
| [0001](0001-arquitectura-hexagonal.md) | Arquitectura hexagonal con adaptadores opcionales | Aceptado |
| [0002](0002-azure-service-bus-y-outbox.md) | Azure Service Bus con Transactional Outbox | Aceptado |
| [0003](0003-autenticacion-microsoft-entra-id.md) | Autenticacion con Microsoft Entra ID | Aceptado |
| [0004](0004-soft-delete-y-concurrencia-optimista.md) | Baja logica y concurrencia optimista | Aceptado |
| [0005](0005-value-objects-y-agregado.md) | Value objects y agregado sin setters publicos | Aceptado |
| [0006](0006-idempotencia-y-paginacion-por-cursor.md) | Idempotency-Key y paginacion por cursor | Aceptado |
| [0007](0007-configuracion-secretos-y-observabilidad.md) | Configuracion validada, Key Vault y observabilidad | Aceptado |
| [0008](0008-ddd-tactico.md) | DDD tactico: contexto, agregado, eventos de dominio y repositorio | Aceptado |

Para crear uno: copiar el formato de cualquier ADR, o `dotnet adr new "titulo"` si se usa la herramienta `dotnet-adr`.
