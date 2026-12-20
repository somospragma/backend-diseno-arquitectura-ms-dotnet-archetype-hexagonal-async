# 0006. Idempotency-Key y paginacion por cursor

- Estado: Aceptado

## Decision

- POST acepta `Idempotency-Key`. El primer request reserva `(owner, key)` insertando en `idempotency_keys`; la clave primaria compuesta es la restriccion unica que cierra la carrera. La respuesta se guarda y los reintentos reciben la misma (cabecera `Idempotent-Replayed: true`). Misma clave con otro cuerpo da 422; mientras el primero sigue en curso da 409; un fallo libera la reserva. Expira a las 24 h (`Persistence__IdempotencyTtl`).
- Los listados usan keyset pagination ordenada por `id` (UUID v7, ordenable por tiempo): `limit` (maximo 100) y `cursor` opaco (base64url del ultimo id). Es estable bajo inserciones y no degrada con paginas profundas, a diferencia de OFFSET.
- Los filtros de busqueda tienen indices propios (propietario, estado, tipo y trigram para el titular).

## Consecuencias

- (+) Reintentos seguros del cliente y paginacion constante en coste.
- (-) No hay saltos a una pagina arbitraria ni conteo total.
