# Runbook: eventos muertos del outbox (DLQ)

Una entrada de `outbox_messages` pasa a `status = 'DEAD'` cuando agota `Outbox__MaxAttempts` (8 por defecto, con backoff exponencial hasta 15 minutos). Se emite la metrica `outbox.dead_lettered`, que debe tener una alarma con umbral mayor que 0.

La cola de Service Bus tiene ademas su propia dead-letter queue (subcola `$deadletterqueue`) para los mensajes que un consumidor no logra procesar. Este runbook cubre ambas.

## A. Entradas DEAD en el outbox (el servicio no pudo entregar)

1. Ver la causa: `last_error` guarda el tipo y el mensaje del ultimo fallo.

```sql
SELECT id, event_type, attempts, last_error, occurred_at
FROM outbox_messages
WHERE status = 'DEAD'
ORDER BY occurred_at;
```

2. Resolver la causa raiz (permisos de la identidad en Service Bus, cola inexistente o llena, mensaje demasiado grande, etc.; ver `dependencia-caida.md`).
3. Reprocesar: devolver la entrada a `PENDING`. El despachador la tomara en el siguiente ciclo y el `MessageId` evita duplicados en el consumidor.

```sql
UPDATE outbox_messages
SET status = 'PENDING', attempts = 0, next_attempt_at = now(), last_error = NULL
WHERE status = 'DEAD' AND id IN ('<event-id-1>', '<event-id-2>');
```

4. Verificar: la fila pasa a `SENT` y `processed_at` queda informado.

## B. Mensajes en la DLQ de Service Bus (el consumidor no pudo procesar)

1. Inspeccionar los mensajes con Service Bus Explorer (Azure Portal) o `az servicebus`. `DeadLetterReason` y `DeadLetterErrorDescription` indican la causa. `MaxDeliveryCountExceeded` en el consumidor de este servicio suele ser una dependencia caida mas tiempo del que cubren los reintentos (`docs/profiles.md`): al recuperarla basta con reenviar.
2. Si el defecto esta en el consumidor, corregirlo y reenviar los mensajes desde la DLQ a la cola principal.
3. Si el mensaje es invalido para siempre (esquema desconocido), documentarlo en el incidente y descartarlo.
4. Comprobar que `schemaVersion` del mensaje es una version soportada por el consumidor (`docs/asyncapi.yaml`).

## Limpieza

Las entradas `SENT` antiguas pueden purgarse (por ejemplo, de mas de 30 dias) con un trabajo programado de la plataforma:

```sql
DELETE FROM outbox_messages WHERE status = 'SENT' AND processed_at < now() - interval '30 days';
```
