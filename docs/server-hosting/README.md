# How to deploy with Docker

## Prerequisites

- Docker installed on your host
- The zip with `server-linux-x64` in its name from the [Releases](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/releases) page

## Running the server

1. Make a folder and put the `Dockerfile` and `docker-compose.yml` from this folder in it
1. Unzip the server into a folder called `StarTruckMP-server` next to them
1. In `docker-compose.yml`, add this line at the end, below `- ./server.json:/app/server.json`. It keeps the server's certificate when you update, so that players don't get a warning:
   ```yaml
         - ./certs:/app/certs
   ```
1. Open a terminal in the folder and create the settings file. Without it, Docker makes a folder with that name and the server can't start:
   * `echo '{}' > server.json`
1. Run the following command to start the server:
   * `docker compose up -d --build`
1. The server will be available at `your-server-ip:7777`, over both TCP and UDP

The [wiki](https://github.com/eternal-desires/StarTruckMP-CodeProtocol/wiki/Hosting-a-server) explains the settings in `server.json`, security and updating.