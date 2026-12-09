# Trybometr XY — Stanowisko do pomiaru siły tarcia 3D

Aplikacja Windows (`.NET WPF`) oraz firmware dla **ESP32-S3** do sterowania dwuosiowym stanowiskiem kartezjańskim XY z odczytem enkoderów oraz 3-osiowego czujnika siły.

## Architektura sprzętowa
* **Sterownik ruchu:** ESP32-S3 (USB-Serial 115200 baud)
* **Silniki krokowe:** 2× NEMA 23 `SM57STH76` + sterowniki `TB6600` (zasilanie 24–36 V DC)
* **Enkodery inkrementalne:** 2× Omron `E6B2-CWZ3E` (zasilanie **5 V DC**, wyjście napięciowe z wewnętrznym pull-up 2 kΩ)
* **Konwersja poziomów 3,3 V ↔ 5 V:** 2× moduł `SN74LVC8T245` (jeden `A→B` dla TB6600, drugi `B→A` dla enkoderów)
* **Pomiar siły 3D:** wzmacniacz **ME-Meßsysteme GSV-4USB** + 3-osiowy czujnik siły **K3D35 10 N** (USB FTDI, 115200 baud, ramki binarne `0xA5 ... 0x0D 0x0A`)
* **Krańcówki (opcjonalnie):** przez moduł optoizolatora `HY-M154` (PC817)

## Mapa pinów ESP32-S3

| Funkcja | Sygnał | GPIO ESP32-S3 | Kierunek / Tor |
| :--- | :--- | :--- | :--- |
| **Oś X (TB6600)** | `X_PUL` / `X_DIR` / `X_ENA` | `GPIO 4` / `5` / `6` | 74LVC8T245 #1 (`DIR=3,3V`, `A→B`) |
| **Oś Y (TB6600)** | `Y_PUL` / `Y_DIR` / `Y_ENA` | `GPIO 7` / `15` / `16` | 74LVC8T245 #1 (`DIR=3,3V`, `A→B`) |
| **Enkoder X (E6B2-CWZ3E)** | `A` (czarny) / `B` (biały) | `GPIO 8` / `9` | 74LVC8T245 #2 (`DIR=GND`, `B→A`) |
| **Enkoder Y (E6B2-CWZ3E)** | `A` (czarny) / `B` (biały) | `GPIO 10` / `11` | 74LVC8T245 #2 (`DIR=GND`, `B→A`) |
| **Krańcówki** | `LIM_X` / `LIM_Y` | `GPIO 17` / `18` | opcjonalnie przez HY-M154 |

> **Uwaga:** E6B2-CWZ3E zasilać **5 V DC** (brązowy = +5 V, niebieski = GND) — nie podłączać do 24 V!

## Funkcje aplikacji Windows (`TrybometrXY.exe`)
* Odczyt na żywo siły w 3 osiach ($F_x, F_y, F_z$), siły tarcia stycznej $F_t = \sqrt{F_x^2 + F_y^2}$, siły wypadkowej 3D $|F|$ oraz współczynnika tarcia $\mu = F_t / |F_z|$.
* Tarowanie (zerowanie), kalibracja pełnej skali / macierzy 3×3 oraz zabezpieczenie **Auto-STOP** przy przeciążeniu czujnika.
* Import dowolnej krzywej trajektorii z pliku **`.dxf`** (`LINE`, `LWPOLYLINE` + łuki `bulge`, `POLYLINE`, `ARC`, `CIRCLE`, `SPLINE`/NURBS).
* Wybór prędkości w jednostkach SI (`mm/s` lub `m/s`), liczby powtórzeń trajektorii oraz trybu *Tam i z powrotem (Ping-Pong)*.
* 3 wykresy czasu rzeczywistego:
  1. Siła w czasie $F(t)$,
  2. Trajektoria XY (krzywa DXF vs rzeczywisty tor z enkoderów),
  3. Zależność siły od trajektorii enkoderów: **Mapa cieplna siły na trajektorii XY** (z wektorami tarcia) oraz **Siła w funkcji przebytej drogi $F(s)$** z nakładaniem cykli.
* Eksport danych i podsumowania cykli do **CSV** (UTF-8 z BOM, separator `;`) — otwiera się bezpośrednio w polskim Excelu.
* Wbudowany **tryb symulacji** (GSV-4USB i ESP32-S3) do testów bez sprzętu.

## Kompilacja aplikacji Windows (`.exe`)
Wymagane `.NET 5.0 SDK` (lub nowsze z obsługą Windows Desktop):
```powershell
dotnet build TrybometrXY.csproj -c Release -o bin/Release_EXE
```
Gotowy plik uruchomieniowy: `bin/Release_EXE/TrybometrXY.exe`.

## Wgranie firmware na ESP32-S3
Otwórz plik `esp32_firmware/TrybometrXY_ESP32S3.ino` w **Arduino IDE**:
* Płytka: `ESP32S3 Dev Module`
* `USB CDC On Boot`: **Enabled** (dla natywnego portu USB-C)
* Wgraj szkic i wybierz port COM ESP32-S3 w aplikacji `TrybometrXY.exe`.
