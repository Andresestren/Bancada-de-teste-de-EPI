# Firmware da bancada DEFA (forca de arco, EN 13819-1) — projeto ESP-IDF.
#
# Compila com o ESP-IDF 5.4 (o mesmo que o PlatformIO espressif32@6.10.0 usa
# com framework = espidf). Ver README.md para compilar e gravar.
cmake_minimum_required(VERSION 3.16)

# Nao restringir COMPONENTS aqui: o PlatformIO injeta um componente proprio
# (__pio_env) e falha se a lista de componentes o deixar de fora.

include($ENV{IDF_PATH}/tools/cmake/project.cmake)

project(defa_firmware)
