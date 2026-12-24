# ESP32-C3 SuperMini Modbus RTU One-Shot ADC 从站固件

对接 `AvaloniaSpi` 上位机的极简 **纯执行器（One-Shot）** Modbus RTU 从站固件，基于 PlatformIO + `eModbus` + `Adafruit ADS1X15`。

## 硬件接线
- **主控**：ESP32-C3 SuperMini（原生 USB-C `Serial` / `HWCDC`）
- **ADC**：ADS1115（I²C 地址 `0x48`，`ADDR` 接 `GND`）
- **I²C 引脚**：`SDA = GPIO8`，`SCL = GPIO9`（`400 kHz`）
- **模拟输入**：`AIN0` 对 `GND`（单端），量程 `±4.096 V`（`GAIN_ONE`，`0.125 mV/LSB`）

## 默认通信参数
- **串口**：`115200` bps，`8N1`
- **从站地址**：`1`
- **默认采样率**：`250 SPS`（代码 `5`）
- **日志静音**：已通过 `-DLOG_LEVEL=0` 与空 `LOGDEVICE` 完全禁用 eModbus ASCII 日志，避免污染二进制 RTU 帧。

## 支持指令
1. **`0x06` 写单个保持寄存器（设置 ADS1115 速率）**
   - 寄存器地址：`0x0000`
   - 速率代码 `0..7`：`0=8`, `1=16`, `2=32`, `3=64`, `4=128`, `5=250`, `6=475`, `7=860` SPS
   - 请求/回显：`01 06 00 00 00 07 C8 08`
2. **`0x41` 自定义功能码（单次触发采 `N` 次返回 32-bit 均值）**
   - 请求（6B）：`[SlaveId:1B][0x41:1B][N:UInt16 BE:2B][CRC16 LE:2B]`
   - 响应（9B）：`[SlaveId:1B][0x41:1B][0x04:1B][Mean:IEEE-754 float32 BE:4B][CRC16 LE:2B]`
   - 每次采集均使用 ADS1115 硬件 `single-shot` 模式（转完自动 `power-down`），无连续采集与缓存残留，确保上位机重试幂等。

## 编译与烧录
```bash
cd esp32c3-supermini-modbus-adc-slaver
pio run
pio run -t upload
```
