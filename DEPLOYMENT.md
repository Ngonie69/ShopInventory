# ShopInventory Production Deployment Guide

## Overview

This guide covers deploying ShopInventory (API + Blazor Web) to production using Docker containers.

## Architecture

```
???????????????????     ???????????????????     ???????????????????
?   Nginx/LB      ???????  Blazor Web     ???????   API Server    ?
?   (Port 80/443) ?     ?  (Port 5107)    ?     ?   (Port 5106)   ?
???????????????????     ???????????????????     ???????????????????
                                ?                        ?
                                ?                        ?
                                ?                        ?
                        ???????????????????     ???????????????????
                        ?   PostgreSQL    ?     ?   SAP B1        ?
                        ?   (Web Cache)   ?     ?   Service Layer ?
                        ???????????????????     ???????????????????
```

## Prerequisites

- Docker 24+ and Docker Compose v2
- PostgreSQL 16+ (or use the included container)
- SSL certificates for HTTPS
- Access to SAP Business One Service Layer
- .NET 10 SDK (for local development only)

## Quick Start

### 1. Clone and Configure

```bash
# Clone the repository
git clone https://github.com/Ngonie69/ShopInventory.git
cd ShopInventory

# Copy and configure environment variables
cp .env.example .env
nano .env  # Edit with your production values
```

### 2. Configure Environment Variables

Edit `.env` with your production values:

| Variable | Description | Required |
|----------|-------------|----------|
| `POSTGRES_PASSWORD` | Database password | ? |
| `JWT_SECRET_KEY` | JWT signing key (64+ chars) | ? |
| `API_KEY_MAIN` | API authentication key | ? |
| `SAP_SERVICE_URL` | SAP B1 Service Layer URL | ? |
| `SAP_COMPANY_DB` | SAP company database name | ? |
| `SAP_USERNAME` | SAP username | ? |
| `SAP_PASSWORD` | SAP password | ? |
| `SAP_CERT_THUMBPRINT` | SAP TLS cert thumbprint for private/self-signed certs | Optional |
| `SAP_WEBHOOK_SECRET` | Shared secret for SAP webhook validation | Required if webhooks are enabled |
| `WEB_APP_URL` | Public URL of web app | ? |
| `CUSTOMER_PORTAL_JWT_SECRET` | Customer portal JWT signing key (32+ chars) | ? |
| `SMTP_*` | Email configuration | Optional |
| `PAYNOW_*` | PayNow credentials for hosted payments and callback verification | Optional |
| `INNBUCKS_*` | InnBucks credentials for payments and callback verification | Optional |
| `ECOCASH_*` | EcoCash credentials for payments and callback verification | Optional |
| `OPENAI_API_KEY` | For AI features | Optional |

`CUSTOMER_PORTAL_JWT_SECRET` is now required in production. If your SAP Service Layer uses a private or self-signed certificate, set `SAP_CERT_THUMBPRINT` to the trusted server certificate thumbprint with spaces removed.

### 3. Build and Deploy

```bash
# Build images
docker-compose build

# Start services
docker-compose up -d

# View logs
docker-compose logs -f
```

### 4. Verify Deployment

```bash
# Check service health
docker-compose ps

# Test API
curl http://localhost:5106/swagger/index.html

# Test Web app
curl http://localhost:5107/
```

## Production Deployment Options

### Option A: Docker Compose (Single Server)

Best for small to medium deployments.

```bash
# Production deployment
docker-compose -f docker-compose.yml up -d

# With Nginx reverse proxy
docker-compose -f docker-compose.yml --profile with-nginx up -d
```

### Option B: Kubernetes

For scalable cloud deployments, convert to Kubernetes manifests:

```bash
# Generate Kubernetes manifests (requires kompose)
kompose convert -f docker-compose.yml
```

### Option C: Azure Container Apps / AWS ECS

Both projects are container-ready. Deploy using your cloud provider's container service.

## SSL/HTTPS Configuration

### Using Nginx (Recommended)

1. Create SSL directory:
```bash
mkdir -p nginx/ssl
```

2. Copy your certificates:
```bash
cp your-cert.crt nginx/ssl/server.crt
cp your-key.key nginx/ssl/server.key
```

3. Create `nginx/nginx.conf`:
```nginx
events {
    worker_connections 1024;
}

http {
    upstream api {
        server shopinventory-api:5106;
    }

    upstream web {
        server shopinventory-web:5107;
    }

    server {
        listen 80;
        server_name your-domain.com;
        return 301 https://$server_name$request_uri;
    }

    server {
        listen 443 ssl http2;
        server_name your-domain.com;

        ssl_certificate /etc/nginx/ssl/server.crt;
        ssl_certificate_key /etc/nginx/ssl/server.key;
        ssl_protocols TLSv1.2 TLSv1.3;

        # Web app
        location / {
            proxy_pass http://web;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection "upgrade";
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
        }

        # API endpoints. The upgrade headers are not optional: NotificationHub is served at
        # /api/hubs/notifications, and without them nginx proxies HTTP/1.0 and drops Upgrade, so
        # the hub handshake hangs until the client times out. A till then sells all day without
        # ever hearing that an invoice was cancelled.
        location /api {
            proxy_pass http://api;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection "upgrade";
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
        }

        # The hub itself: a connection that stays open for a shift, and a handshake that must not
        # be buffered. proxy_buffering on (the default) holds the server's first frame back, which
        # looks exactly like a server that never answered.
        location /api/hubs/ {
            proxy_pass http://api;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection "upgrade";
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
            proxy_buffering off;
            proxy_read_timeout 1h;
            proxy_send_timeout 1h;
        }

        # Swagger UI
        location /swagger {
            proxy_pass http://api;
            proxy_set_header Host $host;
        }
    }
}
```

4. Deploy with Nginx profile:
```bash
docker-compose --profile with-nginx up -d
```

## Database Management

### Initial Setup

The PostgreSQL container automatically creates databases on first run.

### Migrations

Run migrations after deployment:

```bash
# API database migrations
docker exec shopinventory-api dotnet ef database update

# Web cache database migrations  
docker exec shopinventory-web dotnet ef database update
```

### Backups

```bash
# Backup database
docker exec shopinventory-db pg_dump -U shopinventory shopinventory > backup.sql

# Restore database
docker exec -i shopinventory-db psql -U shopinventory shopinventory < backup.sql
```

## Monitoring & Logs

### View Logs

```bash
# All services
docker-compose logs -f

# Specific service
docker-compose logs -f shopinventory-api
docker-compose logs -f shopinventory-web
```

### Health Checks

Both services include health check endpoints:
- API: `http://localhost:5106/swagger/index.html`
- Web: `http://localhost:5107/`

### Log Locations (in containers)

- API: `/app/logs/`
- Web: `/app/logs/`

## Security Checklist

Before going live, ensure:

- [ ] Strong passwords in `.env`
- [ ] JWT secret is 64+ characters
- [ ] API key is unique and secure
- [ ] Customer portal JWT secret is configured and at least 32 characters long
- [ ] SSL/HTTPS is configured
- [ ] SAP certificate thumbprint is configured if SAP TLS is not publicly trusted
- [ ] Database is not exposed externally (remove port mapping in production)
- [ ] Firewall rules are configured
- [ ] `Security.AllowedOrigins` contains only your domain
- [ ] Rate limiting is enabled
- [ ] Regular backups are scheduled

## Troubleshooting

### Container won't start

```bash
# Check logs
docker-compose logs shopinventory-api

# Common issues:
# - Database not ready: wait for postgres health check
# - Missing environment variables: check .env file
# - Customer portal secret missing: set CUSTOMER_PORTAL_JWT_SECRET
```

### API returns 500 errors

```bash
# Check API logs
docker-compose logs shopinventory-api | grep -i error

# Common issues:
# - SAP connection failed: verify SAP_* variables and SAP_CERT_THUMBPRINT when using a private cert
# - Database connection: verify POSTGRES_* variables
```

### Blazor SignalR disconnects

Ensure WebSocket support in your reverse proxy:
```nginx
proxy_http_version 1.1;
proxy_set_header Upgrade $http_upgrade;
proxy_set_header Connection "upgrade";
```

## Scaling

### Horizontal Scaling

For high availability, run multiple instances behind a load balancer:

```yaml
# docker-compose.override.yml
services:
  shopinventory-web:
    deploy:
      replicas: 3
```

**Note:** For multiple API instances, replace `InMemoryInventoryLockService` with Redis-based locking.

## Split payments at the shop till

A shop till sale may be paid with several tenders — part cash, part EcoCash — once
`DesktopSales:SplitPaymentsEnabled` is turned on. It ships `false`, and the order matters, because three
systems must be ready in turn:

1. **Deploy the Fiscalisation platform** that accepts a receipt's `payments` list. A split sale's receipt
   declares each money type with its amount; a platform from before it would sign the receipt as paid
   one way.
2. **Deploy this API.** Its migration `AddDesktopSalePayments` adds the `DesktopSalePayments` table;
   nothing is backfilled, and every existing sale keeps reading as paid with its one tender. With the
   switch still off, a sale sent with `payments` is refused (`DesktopSales.SplitPaymentsDisabled`, a 400
   the till shows) and nothing is sold.
3. **Turn it on**: `DesktopSales__SplitPaymentsEnabled=true` in the environment (or web.config), then
   restart the API — the value is read at start-up. Tills read it from
   `GET api/DesktopIntegration/sales/payment-options` and only then offer the choice.

Turning it off again stops new split sales only; those already taken stay split and keep being
fiscalised, settled and reported from their payments.

## Support

- Documentation: See `/docs` folder
- Issues: GitHub Issues
- Email: support@shopinventory.co.zw
