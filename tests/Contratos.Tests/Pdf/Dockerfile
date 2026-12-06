# Gotenberg dos testes visuais do PDF: a mesma imagem de produção (docker-compose.yml) mais o pdftoppm,
# que transforma cada página do PDF numa imagem. Os dois rodam no container, então o resultado não depende
# do sistema de quem roda o teste (Mac ou o Linux do CI). Trocar a versão aqui muda as imagens de referência.
FROM gotenberg/gotenberg:8.40.0
USER root
RUN apt-get update \
 && apt-get install -y --no-install-recommends poppler-utils \
 && rm -rf /var/lib/apt/lists/*
USER gotenberg
