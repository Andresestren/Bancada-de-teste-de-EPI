idf_component_register(SRCS "main.cpp"
                       INCLUDE_DIRS "."
                       REQUIRES drivers ArduinoJson nvs_flash esp_timer esp_driver_uart log heap freertos)

# Versoes que vao no "ping". O sufixo -idf deixa claro, na tela do programa,
# qual firmware esta gravado na placa durante os testes.
target_compile_definitions(${COMPONENT_LIB} PRIVATE
    FW_VERSION_STR="0.2.0-idf"
    HW_VERSION=100
    HW_VERSION_STR="1.0.0")
