# PDF Modder 3.0.28 — Verificación del instalador en Windows

El instalador escribe y comprueba por SHA-256 cada archivo de la nueva versión
antes de cerrarlo. Así evita tener que volver a abrir `Desinstalar.exe` justo
cuando otro proceso puede estar inspeccionándolo.

Prepara el desinstalador al inicio. Si Windows mantiene bloqueada la activación
de la carpeta verificada, el instalador espera y reintenta durante hasta
30 segundos, mostrando la fase en la ventana. La retirada de la versión
anterior comienza una vez activada y registrada la nueva.
