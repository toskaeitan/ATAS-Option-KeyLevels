# Key-level engine for "CR option key levels". Build from the project root:  docker build -f deploy/Dockerfile -t cr-levels .
FROM python:3.14-slim
ENV PYTHONUNBUFFERED=1 PYTHONDONTWRITEBYTECODE=1 TZ=UTC
RUN useradd --create-home --uid 10001 engine
WORKDIR /app
COPY deploy/requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY engine/ engine/
RUN mkdir -p /data && chown engine:engine /data
USER engine
VOLUME /data
EXPOSE 47615
# The licence is always required here: the image never passes --no-license.
CMD ["python", "-W", "ignore", "engine/server.py", "--host", "0.0.0.0", "--data", "/data", "--license-dir", "/app/engine/public-license", "--env", "/nonexistent"]
