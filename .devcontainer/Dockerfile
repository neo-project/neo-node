FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute

# Install required dependencies for LevelDB and SQLite
RUN apt-get update && \
    apt-get install -y \
    libleveldb-dev \
    sqlite3 \
    libsqlite3-dev \
    librocksdb-dev \
    libsnappy-dev \
    libunwind8-dev \
    && rm -rf /var/lib/apt/lists/*

