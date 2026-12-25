terraform {
  required_version = ">= 1.12.0"
  required_providers {
    google = {
      source  = "hashicorp/google"
      version = "~> 6.0"
    }
  }
}

provider "google" {
  project = var.gcp_project_id
  region  = var.gcp_region
}

variable "gcp_project_id" { type = string }
variable "gcp_region" {
  type    = string
  default = "us-central1"
}
variable "gateway_image" { type = string }
variable "mcp_tools_image" { type = string }
variable "neon_postgres_conn" {
  type      = string
  sensitive = true
}
variable "upstash_redis_conn" {
  type      = string
  sensitive = true
}
variable "synadia_nats_url" {
  type      = string
  sensitive = true
}
variable "oauth_authority" { type = string }

# Python 3.14 MCP Tool Server & JetStream Auditor (Scale-to-Zero Free Tier)
resource "google_cloud_run_v2_service" "mcp_tools" {
  name     = "aegis-mcp-tools"
  location = var.gcp_region

  template {
    scaling {
      min_instance_count = 0
      max_instance_count = 2
    }
    containers {
      image = var.mcp_tools_image
      resources {
        limits   = { cpu = "1", memory = "512Mi" }
        cpu_idle = true
      }
      env {
        name  = "NATS_URI"
        value = var.synadia_nats_url
      }
    }
  }
}

# .NET 10 YARP Control-Plane Gateway & Live Dashboard (Scale-to-Zero Free Tier)
resource "google_cloud_run_v2_service" "gateway" {
  name     = "aegis-gateway"
  location = var.gcp_region

  template {
    scaling {
      min_instance_count = 0
      max_instance_count = 2
    }
    containers {
      image = var.gateway_image
      resources {
        limits   = { cpu = "1", memory = "512Mi" }
        cpu_idle = true
      }
      env {
        name  = "ConnectionStrings__aegisdb"
        value = var.neon_postgres_conn
      }
      env {
        name  = "ConnectionStrings__redis"
        value = var.upstash_redis_conn
      }
      env {
        name  = "ConnectionStrings__nats"
        value = var.synadia_nats_url
      }
      env {
        name  = "AegisAuth__Authority"
        value = var.oauth_authority
      }
      env {
        name  = "McpUpstreams__ToolsBaseUrl"
        value = google_cloud_run_v2_service.mcp_tools.uri
      }
    }
  }
}

output "gateway_url" {
  value = google_cloud_run_v2_service.gateway.uri
}