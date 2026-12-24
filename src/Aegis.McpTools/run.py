import os
import uvicorn

if __name__ == "__main__":
    port = int(os.environ.get("PORT", "8001"))
    uvicorn.run("aegis_mcp_tools.main:app", host="127.0.0.1", port=port, log_level="info")