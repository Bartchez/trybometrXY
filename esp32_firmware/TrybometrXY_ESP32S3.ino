/*
 * TrybometrXY_ESP32S3.ino
 * Firmware dla ESP32-S3:
 * - Sterowanie 2x TB6600 (os X i Y, przez bufor 74LVC8T245)
 * - Kwadraturowy odczyt 2x enkoder E6B2-CWZ3E (4x zbocza na przerwaniach IRAM)
 * - Krańcówki bazujace X i Y (opcjonalne, NC lub NO do GND)
 * - Komunikacja USB-Serial 115200 baud z aplikacja Windows TrybometrXY.exe
 *
 * UWAGA w Arduino IDE dla ESP32-S3:
 *   Plytka: "ESP32S3 Dev Module"
 *   USB CDC On Boot: "Enabled" (jesli uzywasz natywnego portu USB-C / COM4!)
 */

#include <Arduino.h>
#include <math.h>

// ==================== MAPA PINOW ESP32-S3 ====================
static const int PIN_X_PUL = 4;
static const int PIN_X_DIR = 5;
static const int PIN_X_ENA = 6;

static const int PIN_Y_PUL = 7;
static const int PIN_Y_DIR = 15;
static const int PIN_Y_ENA = 16;

static const int PIN_ENC_X_A = 8;
static const int PIN_ENC_X_B = 9;
static const int PIN_ENC_Y_A = 10;
static const int PIN_ENC_Y_B = 11;

static const int PIN_LIM_X = 17;
static const int PIN_LIM_Y = 18;

// W TB6600: HIGH na ENA = silnik wylaczony, LOW = wlaczony
static const bool ENA_ACTIVE_LOW = true;
// Dla krancowek NC do GND: przerwany obwod = HIGH (zmien na false dla NO)
static const bool LIMIT_TRIGGER_HIGH = false;

// ==================== KALIBRACJA (nadpisywana z aplikacji PC przez CFG) ====================
double stepsPerMmX = 320.0;       // np. 1/8 mikrokrok (1600 kr/obr) / skok sruby 5 mm
double stepsPerMmY = 320.0;
double encCountsPerMmX = 800.0;   // np. 1000 P/R * 4 / skok 5 mm
double encCountsPerMmY = 800.0;

// ==================== STAN ENKODEROW (4x kwadraturowo w IRAM) ====================
volatile int64_t encCountX = 0;
volatile int64_t encCountY = 0;
volatile uint8_t prevStateX = 0;
volatile uint8_t prevStateY = 0;

static const int8_t QUAD_TABLE[16] = {
   0, -1,  1,  0,
   1,  0,  0, -1,
  -1,  0,  0,  1,
   0,  1, -1,  0
};

void IRAM_ATTR isrEncX() {
  uint8_t s = ((uint8_t)digitalRead(PIN_ENC_X_A) << 1) | (uint8_t)digitalRead(PIN_ENC_X_B);
  encCountX += QUAD_TABLE[(prevStateX << 2) | s];
  prevStateX = s;
}

void IRAM_ATTR isrEncY() {
  uint8_t s = ((uint8_t)digitalRead(PIN_ENC_Y_A) << 1) | (uint8_t)digitalRead(PIN_ENC_Y_B);
  encCountY += QUAD_TABLE[(prevStateY << 2) | s];
  prevStateY = s;
}

// ==================== STAN RUCHU 2D (KOORDYNOWANY DDA) ====================
int64_t stepPosX = 0;
int64_t stepPosY = 0;

bool isMoving = false;
int64_t moveRemainingSteps = 0;
int64_t moveTotalSteps = 0;
int64_t dxAbs = 0, dyAbs = 0;
int dirX = 1, dirY = 1;
int64_t errAccX = 0, errAccY = 0;
uint32_t stepIntervalUs = 500;
uint32_t lastStepUs = 0;

uint32_t lastTelemetryMs = 0;
String rxBuffer = "";

inline bool readLimitX() {
  bool v = digitalRead(PIN_LIM_X);
  return LIMIT_TRIGGER_HIGH ? v : !v;
}

inline bool readLimitY() {
  bool v = digitalRead(PIN_LIM_Y);
  return LIMIT_TRIGGER_HIGH ? v : !v;
}

void setMotorsEnabled(bool enable) {
  int level = enable ? (ENA_ACTIVE_LOW ? LOW : HIGH) : (ENA_ACTIVE_LOW ? HIGH : LOW);
  digitalWrite(PIN_X_ENA, level);
  digitalWrite(PIN_Y_ENA, level);
}

void sendTelemetry() {
  noInterrupts();
  int64_t exRaw = encCountX;
  int64_t eyRaw = encCountY;
  interrupts();

  double ex = (double)exRaw / encCountsPerMmX;
  double ey = (double)eyRaw / encCountsPerMmY;
  double sx = (double)stepPosX / stepsPerMmX;
  double sy = (double)stepPosY / stepsPerMmY;

  Serial.printf("POS %.4f %.4f %.4f %.4f %d %d %d\n",
                ex, ey, sx, sy,
                isMoving ? 1 : 0,
                readLimitX() ? 1 : 0,
                readLimitY() ? 1 : 0);
}

void startCoordinatedMove(double targetXmm, double targetYmm, double speedMmPerSec) {
  int64_t targetStepsX = llround(targetXmm * stepsPerMmX);
  int64_t targetStepsY = llround(targetYmm * stepsPerMmY);

  int64_t dx = targetStepsX - stepPosX;
  int64_t dy = targetStepsY - stepPosY;

  if (dx == 0 && dy == 0) {
    Serial.printf("DONE %.4f %.4f\n", (double)encCountX / encCountsPerMmX, (double)encCountY / encCountsPerMmY);
    return;
  }

  dirX = (dx >= 0) ? 1 : -1;
  dirY = (dy >= 0) ? 1 : -1;
  dxAbs = llabs(dx);
  dyAbs = llabs(dy);

  digitalWrite(PIN_X_DIR, dirX > 0 ? HIGH : LOW);
  digitalWrite(PIN_Y_DIR, dirY > 0 ? HIGH : LOW);
  delayMicroseconds(10); // czas ustalenia DIR dla TB6600 (min. 5 us)

  moveTotalSteps = max(dxAbs, dyAbs);
  moveRemainingSteps = moveTotalSteps;
  errAccX = 0;
  errAccY = 0;

  // Wylicz interwal kroku z predkosci stycznej [mm/s]
  double distMm = sqrt(pow((double)dx / stepsPerMmX, 2.0) + pow((double)dy / stepsPerMmY, 2.0));
  if (speedMmPerSec < 0.05) speedMmPerSec = 0.05;
  double durationSec = distMm / speedMmPerSec;
  double usPerStep = (durationSec * 1e6) / (double)moveTotalSteps;
  stepIntervalUs = (uint32_t)constrain((long)usPerStep, 25L, 500000L);

  lastStepUs = micros();
  isMoving = true;
}

void serviceStepper() {
  if (!isMoving) return;

  uint32_t now = micros();
  if ((uint32_t)(now - lastStepUs) < stepIntervalUs) return;
  lastStepUs = now;

  bool pulseX = false;
  bool pulseY = false;

  errAccX += dxAbs;
  if (errAccX >= moveTotalSteps) {
    errAccX -= moveTotalSteps;
    pulseX = true;
  }

  errAccY += dyAbs;
  if (errAccY >= moveTotalSteps) {
    errAccY -= moveTotalSteps;
    pulseY = true;
  }

  if (pulseX) {
    digitalWrite(PIN_X_PUL, HIGH);
    stepPosX += dirX;
  }
  if (pulseY) {
    digitalWrite(PIN_Y_PUL, HIGH);
    stepPosY += dirY;
  }

  delayMicroseconds(5); // szerokosc impulsu TB6600 (min. 2.2 us)

  if (pulseX) digitalWrite(PIN_X_PUL, LOW);
  if (pulseY) digitalWrite(PIN_Y_PUL, LOW);

  moveRemainingSteps--;
  if (moveRemainingSteps <= 0) {
    isMoving = false;
    noInterrupts();
    int64_t exRaw = encCountX;
    int64_t eyRaw = encCountY;
    interrupts();
    Serial.printf("DONE %.4f %.4f\n", (double)exRaw / encCountsPerMmX, (double)eyRaw / encCountsPerMmY);
  }
}

bool parseParam(const String &cmd, const char *key, double &outVal) {
  int idx = cmd.indexOf(key);
  if (idx < 0) return false;
  idx += strlen(key);
  int end = cmd.indexOf(' ', idx);
  String sub = (end < 0) ? cmd.substring(idx) : cmd.substring(idx, end);
  outVal = sub.toDouble();
  return true;
}

void handleCommand(String cmd) {
  cmd.trim();
  if (cmd.length() == 0) return;

  if (cmd == "PING") {
    Serial.println("PONG TRYBOMETR_XY_V1");
  } else if (cmd == "STOP") {
    isMoving = false;
    moveRemainingSteps = 0;
    Serial.println("OK STOP");
  } else if (cmd == "ZERO") {
    isMoving = false;
    stepPosX = 0;
    stepPosY = 0;
    noInterrupts();
    encCountX = 0;
    encCountY = 0;
    interrupts();
    Serial.println("OK ZERO");
  } else if (cmd == "HOME") {
    // Proste zerowanie (rozszerz o dojazd do krancowek po ich montazu)
    isMoving = false;
    stepPosX = 0;
    stepPosY = 0;
    noInterrupts();
    encCountX = 0;
    encCountY = 0;
    interrupts();
    Serial.println("OK HOME");
  } else if (cmd.startsWith("ENA ")) {
    bool en = cmd.substring(4).toInt() != 0;
    setMotorsEnabled(en);
    Serial.printf("OK ENA %d\n", en ? 1 : 0);
  } else if (cmd.startsWith("CFG ")) {
    double v;
    if (parseParam(cmd, "SX", v) && v > 0) stepsPerMmX = v;
    if (parseParam(cmd, "SY", v) && v > 0) stepsPerMmY = v;
    if (parseParam(cmd, "EX", v) && v > 0) encCountsPerMmX = v;
    if (parseParam(cmd, "EY", v) && v > 0) encCountsPerMmY = v;
    Serial.printf("OK CFG SX=%.2f SY=%.2f EX=%.2f EY=%.2f\n",
                  stepsPerMmX, stepsPerMmY, encCountsPerMmX, encCountsPerMmY);
  } else if (cmd.startsWith("MOVE ")) {
    double tx = (double)stepPosX / stepsPerMmX;
    double ty = (double)stepPosY / stepsPerMmY;
    double vel = 10.0;
    parseParam(cmd, "X", tx);
    parseParam(cmd, "Y", ty);
    parseParam(cmd, "V", vel);
    startCoordinatedMove(tx, ty, vel);
  } else {
    Serial.printf("ERR UNKNOWN: %s\n", cmd.c_str());
  }
}

void setup() {
  Serial.begin(115200);

  pinMode(PIN_X_PUL, OUTPUT);
  pinMode(PIN_X_DIR, OUTPUT);
  pinMode(PIN_X_ENA, OUTPUT);
  pinMode(PIN_Y_PUL, OUTPUT);
  pinMode(PIN_Y_DIR, OUTPUT);
  pinMode(PIN_Y_ENA, OUTPUT);

  digitalWrite(PIN_X_PUL, LOW);
  digitalWrite(PIN_Y_PUL, LOW);
  setMotorsEnabled(true);

  pinMode(PIN_ENC_X_A, INPUT_PULLUP);
  pinMode(PIN_ENC_X_B, INPUT_PULLUP);
  pinMode(PIN_ENC_Y_A, INPUT_PULLUP);
  pinMode(PIN_ENC_Y_B, INPUT_PULLUP);

  pinMode(PIN_LIM_X, INPUT_PULLUP);
  pinMode(PIN_LIM_Y, INPUT_PULLUP);

  prevStateX = ((uint8_t)digitalRead(PIN_ENC_X_A) << 1) | (uint8_t)digitalRead(PIN_ENC_X_B);
  prevStateY = ((uint8_t)digitalRead(PIN_ENC_Y_A) << 1) | (uint8_t)digitalRead(PIN_ENC_Y_B);

  attachInterrupt(digitalPinToInterrupt(PIN_ENC_X_A), isrEncX, CHANGE);
  attachInterrupt(digitalPinToInterrupt(PIN_ENC_X_B), isrEncX, CHANGE);
  attachInterrupt(digitalPinToInterrupt(PIN_ENC_Y_A), isrEncY, CHANGE);
  attachInterrupt(digitalPinToInterrupt(PIN_ENC_Y_B), isrEncY, CHANGE);

  delay(300);
  Serial.println("READY TRYBOMETR_XY_V1");
}

void loop() {
  serviceStepper();

  while (Serial.available() > 0) {
    char c = (char)Serial.read();
    if (c == '\n' || c == '\r') {
      if (rxBuffer.length() > 0) {
        handleCommand(rxBuffer);
        rxBuffer = "";
      }
    } else if (rxBuffer.length() < 160) {
      rxBuffer += c;
    }
  }

  uint32_t nowMs = millis();
  if (nowMs - lastTelemetryMs >= 20) { // 50 Hz telemetria
    lastTelemetryMs = nowMs;
    sendTelemetry();
  }
}
