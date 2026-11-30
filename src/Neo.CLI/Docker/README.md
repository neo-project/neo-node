# Neo CLI Docker Usage Examples

## Example 1: Install CLI v3.11.3 (with matching plugins)

```bash
# Build the image (v3.11.3 is the default)
docker build -t v3.11.3 .

# Run the container
docker run -d -p 10332:10332 --name neo-node v3.11.3

# Enter the container and test
docker exec -it neo-node bash
curl -X POST http://localhost:10332 -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","method":"getblockcount","params":[],"id":1}'
```

## Example 2: Install CLI v3.11.3 with Plugin v3.10.1

```bash
# Build the image
docker build -t v3.11.3-plugins-3.10.1 --build-arg PLUGIN_VERSION=v3.10.1 .

# Run the container
docker run -d -p 10332:10332 --name neo-node v3.11.3-plugins-3.10.1

# Enter the container and test
docker exec -it neo-node bash
curl -X POST http://localhost:10332 -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","method":"getblockcount","params":[],"id":1}'
```

## Example 3: Install CLI v3.10.1 with Plugin v3.10.1

```bash
# Build the image
docker build -t v3.10.1-plugins-3.10.1 --build-arg CLI_VERSION=v3.10.1 --build-arg PLUGIN_VERSION=v3.10.1 .

# Run the container
docker run -d -p 10332:10332 --name neo-node v3.10.1-plugins-3.10.1

# Enter the container and test
docker exec -it neo-node bash
curl -X POST http://localhost:10332 -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","method":"getblockcount","params":[],"id":1}'
```

## Quick Test Command

Once inside the container, you can also use:
```bash
curl http://localhost:10332 -X POST -H "Content-Type: application/json" -d '{"jsonrpc":"2.0","method":"getblockcount","params":[],"id":1}'
```

This will return the current block count, confirming the CLI is running and responding to RPC calls.
