# Plan de trabajo: piloto de débito y confiabilidad

Este plan orienta la priorización de ZitronSystem hacia un piloto pagado de pruebas y trazabilidad de débito con datos sintéticos. El piloto no incluye redes reales, datos reales de tarjeta ni movimiento de dinero. El plan no reemplaza las especificaciones OpenSpec ni autoriza por sí solo la implementación, el despliegue o la entrega a un cliente.

## Estado y reglas de trabajo

- La revisión de seguridad y corrección sigue abierta. Los hallazgos revisados por código no equivalen a pruebas de explotación o de fallas ejecutadas, y no se ha confirmado la revisión de cada archivo.
- Antes de implementar un cambio, contrastar el hallazgo con el código y las especificaciones vigentes, definir su alcance y sus pruebas, y obtener la autorización correspondiente.
- Para el piloto de débito, ejecutar únicamente la tarea autorizada y respetar sus dependencias y su protocolo de verificación. El handoff indica una tarea por sesión.
- Se permite compilar y ejecutar pruebas cuando sea necesario para implementar o verificar un cambio autorizado. Respetar las restricciones específicas de cada tarea y las instrucciones posteriores del usuario. No usar binarios desactualizados como evidencia del código modificado. Si no hay una verificación permitida, conservar la tarea pendiente y registrar la prueba faltante.
- Usar datos sintéticos e infraestructura aislada. Preservar límites PCI, auditoría, autorización, trazabilidad y las responsabilidades de CardVault e IsoSwitch.

## Ruta priorizada

### 0. Reconciliar la línea base y terminar la revisión

1. Preservar los cambios locales existentes y contrastar los hallazgos con el código, las pruebas y los cambios OpenSpec actuales.
2. Clasificar cada hallazgo como revisado por código, reproducido o pendiente de evidencia; consolidar duplicados sin perder su causa ni sus escenarios.
3. Terminar la revisión de seguridad y corrección pendiente y reflejar sus resultados en el backlog antes de prometer cobertura completa.

### 1. Cerrar brechas de seguridad prioritarias

| Unidad | Alcance propuesto | Evidencia mínima |
| --- | --- | --- |
| Identidad | Evitar tokens de recuperación en logs; revisar revocación al bloquear o resetear cuentas y rotación concurrente de refresh tokens. | Autorización, revocación, concurrencia y ausencia de credenciales en logs. |
| Confianza en eventos | Verificar firmas antes de aplicar eventos Kafka y definir rechazo, reintentos y tratamiento de mensajes inválidos. | Eventos válidos, sin firma y adulterados; los inválidos no producen efectos en ledger. |
| Aislamiento de despliegue | Revisar secretos compartidos, privilegios de base de datos y credenciales administrativas del Compose del repositorio. | Secretos y permisos limitados por servicio; comprobar por separado el entorno de desarrollo. |

Reconciliar estas unidades con [SEC-9](../openspec/changes/sec9-config-secret-remediation/proposal.md). Su propuesta no tiene checklist y contiene supuestos históricos que deben verificarse antes de reutilizarla.

### 2. Ejecutar el plan existente del piloto

Respetar las especificaciones y el orden de [debit-pilot-reliability](../openspec/changes/debit-pilot-reliability/tasks.md):

1. **T1:** distinguir la evidencia de auditoría de autorización y reverso, conservando lecturas históricas e idempotencia.
2. **T2:** registrar el resultado verdadero del reverso y prevenir despachos duplicados.
3. **T3:** publicación durable y recuperación de eventos IsoSwitch.
4. **T4:** eventos agotados del outbox de CardVault y reenvío autorizado; independiente de T1–T3.

T1 está pendiente: existe una prueba preparada, pero falta la implementación y su ejecución contra PostgreSQL. El alcance de T3 y T4 no incluye automáticamente todas las correcciones de autenticación, consumidores o notificaciones.

### 3. Proteger la consistencia financiera

Definir alcances OpenSpec separados para:

- **Facturación:** atomicidad de asignación, pago y ledger; evitar reinicializar saldos ya pagados; definir idempotencia.
- **Disputas:** compensar correctamente el crédito provisional según la resolución.
- **Settlement y contabilidad:** conciliar adiciones a lotes con asientos auditables.
- **Consumidor de transacciones:** evitar que un journal guardado antes del efecto financiero impida la recuperación de un evento fallido.

Probar fallas entre pasos, reintentos, concurrencia y estado persistido en PostgreSQL. No inferir transferencias externas o pérdidas reales sin evidencia.

### 4. Hacer confiables las notificaciones

Reconciliar los hallazgos con [real-notification-channels](../openspec/changes/real-notification-channels/tasks.md): distinguir aceptación del proveedor de entrega confirmada; validar estado y procedencia de callbacks; evitar envíos duplicados; y recuperar eventos de confirmación y entregas agotadas. Revisar además configuración por tenant, administración y observabilidad.

### 5. Preparar y evaluar la entrega del piloto

- **T5:** actualizar runtime y empaquetado a .NET 10 LTS como unidad independiente, con las verificaciones del handoff.
- Reconciliar y completar las puertas de [commercial-product-readiness](../openspec/changes/commercial-product-readiness/tasks.md): divulgación protegida, interfaz, runbook y pruebas.
- **T6:** después de T1–T5 y las puertas comerciales aplicables, ejecutar la evidencia del piloto sintético y registrar la decisión de salida.
- **T7:** el responsable de negocio acuerda sponsor, alcance, métricas, costos y decisión de salida. Puede avanzar en paralelo, pero no habilita por sí solo la entrega.

## Backlog que requiere reconciliación

- **Registro seguro:** la propuesta plantea un registro anónimo, pero el controlador actual exige autorización. Verificar el alcance de invitaciones antes de planificar trabajo nuevo.
- **Salud de IsoAudit:** el checklist figura completo; contrastar sus criterios de aceptación con evidencia actual antes de archivarlo.
- **SWOT y v78:** son exploraciones sin checklist. No tratarlas como funcionalidad aprobada sin revisar su alcance.
- Las casillas de OpenSpec expresan el estado documentado, no demuestran por sí mismas que una capacidad esté implementada o verificada.

## Criterio de avance

Para cada unidad: especificación y alcance autorizados → prueba del problema cuando sea posible → cambio → verificación permitida → evidencia. PostgreSQL y Kafka deben usarse para comprobar sus propias garantías cuando correspondan; un mock no las demuestra. No cerrar tareas ni declarar preparación comercial o regulatoria sin la evidencia y aprobación aplicables.

**Siguiente paso recomendado:** completar la reconciliación del backlog y acordar el alcance de identidad y confianza en eventos; luego ejecutar T1 como primera unidad del piloto, conforme a su handoff.
