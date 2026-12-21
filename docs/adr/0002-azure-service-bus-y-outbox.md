# 0002. Azure Service Bus con Transactional Outbox

- Estado: Aceptado
- Contexto: los eventos de cuenta deben publicarse sin perderse y sin dejar la base de datos inconsistente con lo anunciado. El servicio se despliega en Azure.

## Decision

- El broker es Azure Service Bus (`Azure.Messaging.ServiceBus`); se elimina cualquier dependencia de AWS.
- Patron Transactional Outbox: `IEventPublisher` escribe el evento en la tabla `outbox_messages` con el mismo `DbContext` y dentro de la misma transaccion (`IUnitOfWork`) que el cambio de la cuenta.
- `OutboxDispatcherService` (BackgroundService) lee las entradas vencidas, las envia con `IEventBroker` y las marca como enviadas. Reintenta con backoff exponencial (`BaseDelay * 2^(n-1)` hasta `MaxDelay`). Tras `MaxAttempts` la entrada pasa a `DEAD` y se atiende con el runbook `dlq-outbox`.
- Entrega al menos una vez. El `MessageId` del mensaje es el id del evento y la cola tiene deteccion de duplicados, por lo que los reenvios no llegan duplicados al consumidor.
- Contrato versionado: `schemaVersion` en el mensaje, JSON Schema en `docs/schemas` generado del codigo y comprobado por un test, y `docs/asyncapi.yaml`.
- Autenticacion con identidad administrada (`DefaultAzureCredential`); la cadena de conexion solo existe para el emulador local.

## Alternativas descartadas

- Publicar directamente tras el commit: un fallo del broker deja un evento perdido.
- Service Bus con transacciones distribuidas: no existe un coordinador XA entre PostgreSQL y Service Bus.
- MassTransit: anade una dependencia grande para un caso que cubren ~150 lineas.

## Consecuencias

- (+) Ningun evento se pierde ni se anuncia sin haberse confirmado en la base de datos.
- (-) Latencia del orden del intervalo de sondeo (2 s por defecto) y orden estricto no garantizado tras reintentos.
- (-) Con varias replicas dos despachadores pueden leer la misma entrada: se acepta porque la deduplicacion del broker lo absorbe.
- Si se borra el adaptador de mensajeria, el outbox seguiria acumulando filas: hay que desactivar tambien `Outbox__DispatcherEnabled` y el adaptador de persistencia debe dejar de registrar el publicador.
