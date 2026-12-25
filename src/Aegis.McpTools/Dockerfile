FROM ghcr.io/astral-sh/uv:python3.14-bookworm-slim
WORKDIR /app
COPY pyproject.toml uv.lock ./
RUN uv sync --frozen --no-dev
COPY aegis_mcp_tools/ ./aegis_mcp_tools/
COPY run.py ./
ENV PORT=8080
EXPOSE 8080
CMD ["uv", "run", "--no-dev", "uvicorn", "aegis_mcp_tools.main:app", "--host", "0.0.0.0", "--port", "8080"]