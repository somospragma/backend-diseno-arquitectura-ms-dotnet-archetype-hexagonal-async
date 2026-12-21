# 0001. Arquitectura hexagonal con adaptadores opcionales

- Estado: Aceptado
- Contexto: el servicio debe poder cambiar de tecnologia de persistencia, cache o mensajeria sin tocar la logica de negocio, y cada capacidad debe poder quitarse si un proyecto derivado no la necesita.

## Decision

- `domain/` (Model, Ports, UseCases) usa solo la BCL. Define los puertos como interfaces con prefijo `I`.
- `infrastructure/driven-adapters/*` implementa los puertos (PostgreSQL, Redis, Service Bus, HTTP). Cada adaptador es un proyecto independiente, interno y borrable: ningun adaptador referencia a otro.
- `infrastructure/entry-points/Api` solo conoce casos de uso y puertos; `application/` es la unica raiz de composicion que conoce todos los adaptadores.
- Un caso de uso nunca llama a otro caso de uso.
- Las reglas se verifican con `ArchitectureTests` (ArchUnitNET) y con el validador estructural de la politica.

## Consecuencias

- (+) El dominio se prueba sin infraestructura y con cobertura minima del 90 %.
- (+) Quitar el adaptador de cache o de mensajeria es borrar un proyecto y una linea en `ServiceRegistration`.
- (-) Mas proyectos y mapeos entre entidades de persistencia y modelo de dominio.
