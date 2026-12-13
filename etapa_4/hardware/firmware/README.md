# Firmware da bancada (ESP-IDF 5.4)

Firmware da placa da bancada, para o ESP32-S3-WROOM-1-N8, escrito em C++ sobre o ESP-IDF 5.4 e o FreeRTOS. O funcionamento está descrito no [README da Etapa 4](../../README.md#4-implementação-do-firmware) e as instruções de compilação e gravação no [README do hardware](../README.md#como-compilar-e-gravar).

| Pasta ou arquivo | Conteúdo |
| :--- | :--- |
| `main/main.cpp` | criação das tarefas, leitura dos comandos e montagem da telemetria |
| `main/pins.h` | pinagem da placa e endereços I2C |
| `components/drivers/` | uma classe por componente ou função (`ADS1232`, `MedidorForca`, `Eixo`, `Rotinas`, `TMCDriver`, `Tmc2209Uart`, `INA226`, `AmbienteBme280`, `LedWs2812` e `MemoriaNvs`), mais os módulos `barramento_i2c` e `porta_usb` |
| `components/bme280/` | API oficial da Bosch para o BME280 (licença BSD-3) |
| `components/ArduinoJson/` | biblioteca ArduinoJson 6.21.5 (licença MIT), para montar e ler as mensagens JSON |
| `sdkconfig.defaults` | configuração do ESP-IDF (CPU a 240 MHz, FreeRTOS a 1000 Hz, console na USB) |
| `partitions.csv` | tabela de partições da flash de 8 MB |
| `platformio.ini` | ambiente do PlatformIO com o framework ESP-IDF |
