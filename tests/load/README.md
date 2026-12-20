# Pruebas de carga (k6)

`accounts.js` ejecuta un flujo realista (crear con `Idempotency-Key`, leer, actualizar con `If-Match` y listar) a una tasa de llegada constante y falla si se incumplen los umbrales:

| Metrica | Umbral |
|---|---|
| `http_req_duration` | p95 menor que 300 ms y p99 menor que 800 ms |
| `http_req_failed` | menos del 1 % |
| `http_reqs` | tasa mayor que `TARGET_RPS` (rendimiento sostenido) |
| `dropped_iterations` | menos de 10 |

```bash
k6 run -e BASE_URL=https://accounts.<ambiente>.example.com -e ACCESS_TOKEN=<token de Entra ID> -e TARGET_RPS=50 tests/load/accounts.js
```

Ejecutar contra un ambiente de pruebas, nunca contra produccion. El workflow `load-test.yml` lo lanza manualmente (`workflow_dispatch`) con la URL y el token como secretos del repositorio. Los umbrales se ajustan al SLO del ambiente.

Validar la sintaxis y las opciones sin ejecutar carga: `k6 inspect tests/load/accounts.js`.
