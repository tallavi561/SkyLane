# אפיון מערכות דמה לבדיקת מערכת ניטור (`FleetStream` & `IntelliPipe`)

מסמך זה מגדיר **שתי מערכות בדיקה נפרדות ועצמאיות** (Test Harness) המותאמות להרצה נוחה וחסכונית במשאבים על **מחשב אישי**, במטרה לספק כיסוי רחב של תקלות נפוצות, בידוד רעשים מלא ומדידה מדויקת של איכות הניטור.

---

## 1. עקרונות משותפים לשתי המערכות

* **בידוד מוחלט (Zero Contamination):** כל מערכת מדמה אופי תעבורה שונה לחלוטין כדי לאפשר בדיקה ממוקדת של כל תקלה בנפרד, או הרצת שתי תקלות במקביל לבדיקת **False Correlation**.
* **תשתית קלה למחשב האישי:** שימוש ב-**Redpanda** (תואם 100% ל-Kafka API, צורך כ-150–250MB RAM ללא JVM) במקום Kafka מסורתי, ו-UI רזה שמוגש ישירות מתוך אחד השירותים (`/ui`) כדי לחסוך קונטיינרים.
* **חוזה לוגים אחיד (`JSON` ל-`stdout`):** שדות חובה בכל שורה לצורך אינדוקס וקורלציה:
  * `ts` (זמן כתיבת הלוג)
  * `eventTs` (זמן האירוע המקורי)
  * `level` (`INFO` | `WARN` | `ERROR` | `FATAL`)
  * `system` (`fleetstream` | `intellipipe`)
  * `service`
  * `traceId`, `spanId`, `parentSpanId`, `requestId`
  * `tenantId`, `region`
  * `msg`
* **קובץ / לוג `Ground Truth` נפרד:** ה-`Fault Controller` מתעד כל הזרקת תקלה למקור שמערכת הניטור **אינה** קוראת (`incidentId`, `system`, `faultType`, `startTs`, `endTs`, `targetService`, `params`), כדי לחשב אוטומטית `Detection Time` ו-`Root Cause Accuracy`.

---

## 2. מערכת א׳ — `FleetStream` (זרימה, תורים ו-State מבוזר)

**מטרה:** לדמות צי של מאות רחפנים/רכבים שמזרים טלמטריית GPS בזמן אמת דרך תור הודעות (Redpanda), מעובד באצוות ומעדכן מצב גיאוגרפי והתראות.  
**אופי התעבורה:** נפח גבוה (High RPS), הודעות קטנות ומהירות, עיבוד אסינכרוני, תלות בסדר זמנים וב-State.

### ארכיטקטורה ורכיבים
```text
[Telemetry Generator] ──► [Ingest API + /ui] ──► [Redpanda: gps-events]
                                                          │
                                     ┌────────────────────┴────────────────────┐
                                     ▼                                         ▼
                            [Geo-Fence Worker]                        [State & History Worker]
                                     │                                         │
                                     ▼                                         ▼
                              [Alerts / Webhook]                       [DB + Redis Cache]
                                                                               │
                                                                        [DLQ Topic]
```

* **Telemetry Generator:** מדמה `N` כלים (`deviceId`) המשדרים קואורדינטות, מהירות, גובה, `seqNum` ו-`eventTs`; תומך ב-`bursts` אזוריים.
* **Ingest API (`/ui` מובנה):** קולט הודעות ב-Batch או בודדות, מצמיד `traceId`/`ingestTs`, מאמת סכימה בסיסית ומפרסם ל-Redpanda.
* **Geo-Fence Worker:** קורא מהתור, בודק חציית פוליגונים ומייצר אירועי התראה.
* **State & History Worker:** שומר מיקום אחרון ב-Cache והיסטוריה ב-DB.
* **Fault Controller:** הזרקת תקלות לפי `tenantId`, `region`, `deviceId`, אחוז הזרקה ו-`TTL`.

### דרישות UI — `FleetStream`
מוגש כעמוד HTML/JS קל בנתיב `/ui` של ה-`Ingest API` (עם SSE או polling):
* **מפה חיה (Leaflet / Canvas):** נקודות כלים שזזות לפי `eventTs` עם צבע שונה לכלים שחצו `Geo-Fence` או נמצאים ב-`Stale State`.
* **פאנל עומס ותור:** מוני הודעות לשנייה (RPS), הערכת `Consumer Lag` וגודל ה-`DLQ`.
* **פאנל הזרקת תקלות:** כפתורי הפעלה/כיבוי ל-`Lag Spike`, `Poison Pill`, `Clock Skew`, `Duplicate` ו-`DB Lock`, כולל בחירת `TTL` ו-`tenantId`.
* **פס Ground Truth:** חיווי עדין בראש המסך המציג אילו תקלות פעילות כרגע.

### קטלוג תקלות — `FleetStream`
| תקלה | אופן הזרקה | סימפטומים במערכת הניטור | מה נבדק בניטור |
| :--- | :--- | :--- | :--- |
| **Consumer Lag Spike** | האטת `Geo-Fence Worker` או `burst` של `x10` | `offset lag` גדל, פער בין `eventTs` ל-`processTs` | זיהוי צוואר בקבוק אסינכרוני ללא שגיאות HTTP |
| **Poison Pill Loop** | הודעה בודדת עם payload/קואורדינטות חריגות | `restart` / crash loop של worker, מילוי `DLQ` | קישור קריסת תהליך/קונטיינר להודעה ספציפית |
| **Out-of-Order / Clock Skew** | שליחת אירועים עם `eventTs` באיחור של 2–10 דקות | קפיצות מהירות לא הגיוניות, התראות `Geo-Fence` שגויות | הבחנה בין `eventTs` ל-`ingestTs` |
| **Duplicate / Retry Storm** | דילוג על `commit` ל-offset לאחר עיבוד | עליית RPS ל-DB, כפילויות באירועים | זיהוי עיבוד כפול וכשלי `ack` |
| **Stale Reads / Cache Drift** | ביטול `invalidation` או השהיית סנכרון Cache-DB | `200 OK` תקין אך החזרת מיקום ישן | ניטור עקביות נתונים (State Integrity) |
| **DB Write Concern / Lock** | נעילה/עיכוב על `deviceId` חם או `tenant` | `tx timeout` בכתיבה, עליית `lag` במעלה הזרם | זיהוי חלחול `backpressure` מה-DB לתור |

---

## 3. מערכת ב׳ — `IntelliPipe` (עיבוד סינכרוני, אלגוריתמים ו-AI Mock)

**מטרה:** לדמות צינור עיבוד כבד (כגון OCR/ניתוח מסמכים או חישוב מסלול מורכב) המריץ אלגוריתם עתיר-חישוב, פונה ל-API חיצוני מבוסס AI ומחזיר תשובה מובנית.  
**אופי התעבורה:** נפח נמוך-בינוני, בקשות כבדות ואיטיות, שרשראות סינכרוניות עמוקות, רגישות ל-`p99`, `retries` ומכסות.

### ארכיטקטורה ורכיבים
```text
[Client Load Gen] ──► [API Gateway] ──► [Orchestrator Service + /ui]
                                                │
                         ┌──────────────────────┼──────────────────────┐
                         ▼                      ▼                      ▼
                   [Algo Engine]        [AI Gateway Mock]      [Result Store / DB]
                  (CPU / Memory)     (Latency / 429 / Drift)   (Connection Pool)
```

* **Client Load Gen:** שולח בקשות בגדלים שונים (`small` / `large`) עם `tenantId` ו-`idempotencyKey`.
* **API Gateway:** אוכף `timeout` קשיח, מכסות ראשוניות והעברת Headers לקורלציה.
* **Orchestrator Service (`/ui` מובנה):** מנהל זרימה סינכרונית, `retry` עם `backoff` ו-`circuit breaker` (ניתן לכיבוי).
* **Algo Engine:** חישוב סינתטי (CPU/Memory) להדמיית `GC pause` או `OOM`.
* **AI Gateway Mock:** מדמה ספק AI חיצוני עם השהיה לפי גודל קלט, `429`, `schema drift` ו-`confidence` משתנה.

### דרישות UI — `IntelliPipe`
מוגש כעמוד HTML/JS קל בנתיב `/ui` של ה-`Orchestrator Service`:
* **טבלת בקשות חיה:** הצגת `traceId`, `tenantId`, סטטוס (`200`/`429`/`504`), לייטנסי (`p50`/`p99` קצר), ערך `confidence` וסימון `Schema Drift`.
* **משגר בקשות ידני:** כפתורים לשליחת בקשת `small`, `large`, או `burst` מיידי.
* **מתגי תקלות ל-AI Mock ו-Algo:** הפעלת `429` ל-`tenantId` ספציפי, `Timeout Cascade`, `Memory/CPU Spike`, `Schema Drift` ו-`Silent Quality Regression`.
* **פס Ground Truth:** הצגת התקלות הפעילות כרגע לבקרה ויזואלית.

### קטלוג תקלות — `IntelliPipe`
| תקלה | אופן הזרקה | סימפטומים במערכת הניטור | מה נבדק בניטור |
| :--- | :--- | :--- | :--- |
| **Timeout Cascade** | האטת `AI Mock` מעל ה-timeout של ה-Gateway (ללא Circuit Breaker) | גל `504` ב-Gateway, תקיעת connections | איתור שורש תקלה עמוק למרות שגיאות בשכבה העליונה |
| **Quota / Rate Limit (`429`)** | חסימת `tenantId` ב-`AI Mock` ל-`TTL` מוגדר | עליית `429` ממוקדת ללקוח, ריבוי retries | פילוח לפי `tenantId` וזיהוי חריגת מכסה |
| **Retry Storm** | `503` רגעי מ-`AI Mock` + ביטול `jitter` | הכפלה/שילוש קריאות פנימיות וקריסה שניונית | זיהוי Amplification Factor |
| **Tail Latency Spike (`p99`)** | השהיה כבדה רק על אחוז קטן מבקשות `large` | `p50` תקין, זינוק חד ב-`p99` | רגישות לחריגות זנב מעבר לממוצעים |
| **Memory Leak / CPU Throttling** | צבירת אובייקטים ב-`Algo Engine` או עומס CPU | עלייה מונוטונית ב-RSS עד `OOMKilled` (`Exit 137`) | קורלציה בין מדדי תשתית ללייטנסי אפליקטיבי |
| **Schema Drift** | שינוי מפתח ב-JSON של `AI Mock` | `200 OK` ב-API אך `ParseError` ב-Orchestrator | זיהוי שבירת חוזה מול ספק חיצוני |
| **Silent Quality Regression** | הורדת `confidence` מתחת לסף העסקי | ללא שגיאות HTTP או חריגות לוג מובהקות | זיהוי דגרדציה סמנטית/לוגית |

---

## 4. תשתית הרצה מקומית (Redpanda ב-Docker)

```yaml
services:
  redpanda:
    image: docker.redpanda.com/redpandadata/redpanda:latest
    command:
      - redpanda start
      - --overprovisioned
      - --smp 1
      - --memory 256M
      - --reserve-memory 0M
      - --node-id 0
      - --check=false
      - --kafka-addr PLAINTEXT://0.0.0.0:9092,OUTSIDE://0.0.0.0:19092
      - --advertise-kafka-addr PLAINTEXT://redpanda:9092,OUTSIDE://localhost:19092
    ports:
      - "19092:19092"
      - "9092:9092"
```

---

## 5. תרחישי בדיקה מומלצים (Benchmark)

1. **בדיקת בידוד:** הזרקת `429` ב-`IntelliPipe` במקביל ל-`burst` רגיל ב-`FleetStream` — וידוא שאין שיוך שגוי של התקלה בין המערכות.
2. **בדיקת קסקדה:** הזרקת `DB Write Concern / Lock` ב-`FleetStream` ומדידת זמן הזיהוי עד לחיבור ל-`Consumer Lag`.
3. **בדיקת עיוורון סטטוסים:** הזרקת `Silent Quality Regression` ב-`IntelliPipe` ובדיקה האם נוצרת התראה למרות שיעור `200 OK` גבוה.