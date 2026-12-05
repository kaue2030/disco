# TeleDisco — análisis y propuestas de innovación

Documento de trabajo: qué tiene hoy el motor, qué falta de verdad en el código (no solo en el README),
y qué ideas serían **únicas** frente a "Telegram como drive" genéricos. Nada de esto está implementado
salvo donde se indica.

---

## 1) Qué existe hoy (estado real, verificado en el código)

| Área | Estado |
| --- | --- |
| MTProto directo (`WTelegramClient`) | ✅ login QR/teléfono + 2FA; canal privado `broadcast` sin username |
| WebDAV interno (Kestrel) | ✅ PROPFIND/GET+Range/PUT/MKCOL/MOVE/COPY/DELETE/LOCK/PROPPATCH, Basic Auth 256-bit, anti-`Origin` |
| Montaje `T:` | ✅ rclone + WinFsp, `--vfs-disk-space-total-size 1P`, cache conmutable de unidad |
| Chunking > 1,9 GB | ✅ chunks + remontaje con `Range` cruzando chunks |
| Índice | ✅ JSON GZip publicado y fijado (pin con backoff `FLOOD_WAIT`), reconstruible desde el historial |
| Fila | ✅ concurrencia 1–2, pausa, pausa por `FLOOD_WAIT`, retomada tras cierre (staging) |
| Lixeira "Fuera de la unidad" | ✅ suave (no borra la mensaje hasta vaciar) |
| Seguridad | ✅ DPAPI, `LogSanitizer`, sin secretos en argv/logs |
| UI WPF + bandeja | ✅ 5 áreas; demo web en `apps/TeleDisco.Web` |
| Bridge headless | ✅ `tools/teledisco-bridge` (Node/gramJS) para vincular cuenta real en Linux/macOS/servidor |

**Huecos reales encontrados (código, no opinión):**

1. **`AppSettings.EncryptionEnabled` existe pero no se usa en ningún sitio.** `EncryptionMetadata`
   (algoritmo/salt/nonce/originalSize) está modelado, pero no hay derivación de clave, cifrado ni descifrado.
   Es una promesa de privacidad que hoy no se cumple.
2. **El `SHA-256` por chunk se calcula al *escribir*, pero no se re-verifica al *leer*** → bit-rot silencioso.
   Evidencia: `ChunkedStreamService.cs:94/130` calcula y guarda `Sha256`; no existe ninguna comparación en
   `WebDavMiddleware`/`ChunkedStreamService` al servir rangos (grep de `SequenceEqual`/comparaciones: 0 resultados).
3. **Sin deduplicación**: subir dos veces el mismo archivo duplica GB en la nube.
4. **Sin reintentos/backoff propios por job** más allá del `FLOOD_WAIT`; sin prioridades ni reserva de ancho de banda.
5. **Sin cifrado al vuelo ni del índice**: índice GZip en claro dentro del canal (metadatos visibles).
6. **Sin miniaturas/PREVIEW** en el WebDAV (`PROPFIND` no expone `getcontenttype`/thumbnails); Windows Explorer
   no muestra vistas previas.
7. **`1 PB` es solo una etiqueta de rclone**: no hay cuota real, ni informes de uso, ni alertas.
8. **Sin verificación de integridad del archivo completo** (solo por chunk) ni reparación.
9. **Un solo canal**: sin reparto por carpetas entre varios canales/cuentas (límite práctico de 1 canal).
   *Nota*: `IndexRepository.CopyDetailedAsync` **sí** clona sin re-subir (ya hay base para dedup lógico);
   la deduplicación por *contenido* (mismo hash en dos rutas distintas) es lo que falta.
10. **Sin modo espejo entre dos cuentas** (tú y tu socio) ni multi-dispositivo con índice firmado.

---

## 2) Ideas que aportan valor inmediato (alto impacto / bajo coste)

### A. Cifrado real de extremo a extremo (completar lo que ya está modelado)
- AES-256-GCM por chunk, clave derivada con **Argon2id** de una passphrase (≠ `api_hash`).
- Nombre de archivo cifrado en la *caption* del mensaje (no en texto plano en el canal).
- Índice cifrado y firmado; el canal solo ve blobs y metadatos mínimos.
- **Único**: diría "ni el propio Telegram puede leer tus backups", que es exactamente lo que buscan los
  que usan `pg_dump`/`.zip` sensibles. Hoy la promesa existe en la UI y no en el código: es la brecha más grave.

### B. Integridad verificable (anti-bit-rot)
- Ya guardas `Sha256` por chunk al escribir: **re-verifica en cada lectura** y ofrece "Reparar desde staging".
- Manifiesto Merkle del archivo completo + `fsck` programado que recorre el canal y marca corruptos.
- **Único**: nadie en el ecosistema "Telegram-drive" hace `fsck` con Merkle sobre chunks de Telegram.

### C. Deduplicación por contenido (ahorra GB reales)
- Hash BLAKE3 del archivo → si ya existe, se crea un **hardlink lógico** en el índice (0 bytes de subida).
- Bajo coste porque el índice ya es central.

### D. Reintentos con backoff exponencial + jitter y prioridades de cola
- 3 reintentos con jitter para `RPC_CALL_FAIL`, `FILE_REFERENCE_EXPIRED` (ya manejado), timeouts.
- Prioridad: "restaurar" > "abrir archivo" > "subir" (que un backup enorme no bloquee abrir un PDF).

### E. Cuota virtual editable y honesta
- Elegir 1 PB / 1 TB / real; mostrar **uso estimado** y avisar al pasar el 80 % del límite *práctico*
  del Telegram (≈4 GB gratis / 2 GB por archivo).
- Evita la decepción de "tengo 1 PB" con 4 GB reales.

### F. Miniaturas y `getcontenttype` en PROPFIND
- Para `jpg/png/mp4/pdf`: generar thumb al subir (WTelegram ya devuelve `thumbnail`), y servirlo en
  `/__thumbs/...`; añadir `getcontenttype`/`getetag` al XML.
- **Impacto UX enorme** en Windows Explorer (vistas previas reales).

---

## 3) Ideas **únicas** (diferenciación, más ambiciosas)

### 1. "Time Machine de Telegram" (versionado inmutable por revisiones)
Como el índice ya es un snapshot con `rev=N` **fijado** en el canal: monta un
`/__snapshots/<fecha>/...` **de solo lectura** que te deja ver/restaurar cualquier versión de una carpeta
en el tiempo. Cada `rev` ya existe físicamente en Telegram (pins). Coste bajo, poder alto.
*Nadie lo ofrece: iCloud/Dropbox cobran versionado; aquí ya está pagado en el canal.*

### 2. Zero-Knowledge Sync entre dos personas (pareja/socio)
Canal compartido + clave fuera de banda (QR). Cada uno monta `Z:` y ve los archivos del otro sin que
ningún servidor vea nada. Con el cifrado del punto 2-A, se vuelve un "Dropbox compartido sin Dropbox".

### 3. `tió` de recuperación: Self-healing Index
Si el índice fijado desaparece (borrado por error, cuenta nueva), reconstruir desde **N pines + checksum
de cabecera** y verificar contra Merkle. Ya existe `RebuildIndex`; falta el *auto-heal* + reporte.

### 4. Modo "Append-only archive" para cumplimiento
Carpeta `/Archivo-Legal/` inmutable (ni MOVE ni DELETE; el WebDAV devuelve 403): útil para tickets/facturas
con valor probatorio en España/LatAm (cumple "no repudio" sin servidor de terceros).

### 5. **TeleDisco Relay** (P2P entre PCs)
Dos equipos con el mismo canal, sin cuenta nueva: el PC A publica un "offer" cifrado en el canal, el B lo lee,
y sincronizan por WebDAV directo (Wi-Fi local) sin pasar por Telegram. Telegram solo como "DNS/correo".
*Reduce `FLOOD_WAIT` y multiplica velocidad en LAN.*

### 6. Motor de "lifecycle"/retención inteligente
Reglas declarativas: `keep 24h en staging`, `mover a /Frío` tras 90 días, `borrar duplicados > 1 copia`.
Para backups `pg_dump`: rotación **GFS** (diario/semanal/mensual) calculada en el propio índice.

### 7. "Bot de rescate" con el mismo `api_id`
Un bot (`BotFather`) que, si pierdes el PC, te deja pedir `/exportar` y te reenvía el índice + los archivos
por el propio chat. Sin abrir nada local.

### 8. Verificación cruzada con el móvil
El móvil abre el canal `Armazenamento` y, con una mini-app (TWA/Telegram WebApp), calcula el SHA de los
blobs descargados y los compara con el índice → "verificado en 2 dispositivos" (prueba de integridad real).

---

## 4) Advertencia importante (legal / ToS)

Usar Telegram como *cloud* para backups propios es una zona gris: los **Términos de Servicio de Telegram**
limitan el uso a "almacenamiento personal", y el abuso masivo de canales puede acarrear limitaciones de cuenta
(`FLOOD_WAIT` largos, `PEER_FLOOD`, hasta suspensión). Recomendaciones que **no** deben faltar en el producto:

- No usar como CDN público ni compartir enlaces de los archivos.
- Limitar a 2–4 GB por cuenta no-Premium (Premium sube el techo, pero no es infinito).
- **Nunca** única copia: `3-2-1` (3 copias, 2 medios, 1 fuera).
- 2FA obligatorio + auto-borrado por inactividad alto (si la cuenta muere, los datos se van).

Cualquier feature de "compartir/canal público" sería justo lo que dispara el abuso: **no hacerlo**.

---

## 5) Priorización sugerida

| Prioridad | Idea | Esfuerzo | Impacto |
| --- | --- | --- | --- |
| P0 | A. Cifrado E2E real (o quitar la opción de la UI) | M | Alto (seguridad/verdad) |
| P0 | B. Verificación SHA-256 al leer + `fsck` | S | Alto (anti corrupción) |
| P0 | D. Reintentos con backoff + prioridades | S | Alto (robustez) |
| P1 | F. Miniaturas + `getcontenttype` | M | Alto (UX Explorer) |
| P1 | C. Deduplicación | S | Medio (ahorro) |
| P1 | 1. Time Machine de snapshots | M | Alto (diferenciación) |
| P2 | E. Cuota honesta | S | Medio |
| P2 | 5. Relay P2P LAN | L | Alto (velocidad) |
| P3 | 2/3/4/6/7/8 | L | Diferenciación |

*(S = días, M = 1–2 semanas, L = mes; para un solo dev)*

---

## 6) Cómo lo haría yo, técnicamente (sin humo)

- **Cifrado**: `AesGcm` (.NET 8 nativo) + `Rfc2898DeriveBytes.Pbkdf2`/Argon2 vía lib; clave en DPAPI,
  nonce por chunk, AAD = ruta en minúsculas. El `Sha256` **del ciphertext**, no del plaintext.
- **fsck**: job con límite de velocidad que recorre el índice, descarga 1 chunk de cada archivo, compara,
  y publica un `report.rev.json` en el canal (mismo mecanismo de snapshot/pin).
- **Reintentos**: `Policy` casero (sin libs) con `attempts=3`, `delay = 2^n * 500ms + rand(0..300)`, solo para
  errores transitorios; los `FLOOD_WAIT` ya tienen su canal propio.
- **Thumbs**: al subir, `WTelegramClient` da `Photo/Document thumb`; guardar bytes en `/index/thumbs/<sha>.jpg`
  (local, no en el canal) y servirlos por `GET /__thumbs/...` sin auth (o con auth — decidir).
- **Time Machine**: `PROPFIND /__snapshots/` lista `rev` desde `channel.json` (ya guardas ids de snapshot);
  `GET /__snapshots/rev-142/ruta` descarga ese blob histórico y reconstruye la jerarquía.
- **Dedup**: `BLAKE3` (rápido) al `PUT`; si coincide y `size` coincide → `IndexRepository.AddHardlink`.

---

## 7) Qué añadiría a este repo ya mismo (orden de commits)

1. `fix(core): verificar Sha256 al leer + reportar ERROR de integridad` (B).
2. `feat(core): retry backoff + prioridad de cola` (D).
3. `feat(core): encryption AES-GCM real + Argon2id` (A) — o **borrar** `EncryptionEnabled` de la UI hasta que exista.
4. `feat(webdav): getcontenttype/getetag + thumbs` (F).
5. `feat(index): dedup BLAKE3` (C).
6. `feat(snapshots): Time Machine /__snapshots` (1).

---

## 8) Riesgo de producto (lo que yo diría en una demo)

"TeleDisco no compite con Dropbox en capacidad real; compite en **propiedad y auditabilidad**:
tus backups viven en *tu* cuenta, cifrados, con índice reproducible y sin servidor intermediario.
Lo que hay que vender no es '1 PB', es 'nadie más puede leerlo y tú puedes probar que está intacto'."

Si quieres, implemento ya el **P0** (1, 2 y 3) con tests, y dejo *Time Machine* y deduplicación como siguiente PR.
