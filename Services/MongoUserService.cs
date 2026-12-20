using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace jomav4_api.Services;

public sealed class MongoUserService(IMongoDatabase database)
{
    private readonly IMongoCollection<UserRecord> _users = database.GetCollection<UserRecord>("users");
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private bool _indexesReady;

    public static string NormalizeUsername(string username) => username.Trim().ToLowerInvariant();

    public async Task EnsureIndexesAsync(CancellationToken cancellationToken)
    {
        if (_indexesReady)
        {
            return;
        }

        await _indexLock.WaitAsync(cancellationToken);
        try
        {
            if (_indexesReady)
            {
                return;
            }

            await _users.Indexes.CreateManyAsync(
                [
                    new CreateIndexModel<UserRecord>(
                        Builders<UserRecord>.IndexKeys.Ascending(x => x.PhoneNumber),
                        new CreateIndexOptions { Unique = true }),
                    new CreateIndexModel<UserRecord>(
                        Builders<UserRecord>.IndexKeys.Ascending(x => x.UsernameNormalized),
                        new CreateIndexOptions { Unique = true })
                ],
                cancellationToken);
            _indexesReady = true;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    public async Task<UserRecord?> FindByPhoneAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        await EnsureIndexesAsync(cancellationToken);
        return await _users.Find(x => x.PhoneNumber == phoneNumber).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> ExistsByPhoneAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        await EnsureIndexesAsync(cancellationToken);
        return await _users.Find(x => x.PhoneNumber == phoneNumber).AnyAsync(cancellationToken);
    }

    public async Task<bool> ExistsByUsernameAsync(string username, CancellationToken cancellationToken)
    {
        await EnsureIndexesAsync(cancellationToken);
        var normalized = NormalizeUsername(username);
        return await _users.Find(x => x.UsernameNormalized == normalized).AnyAsync(cancellationToken);
    }

    public async Task<UserRecord> CreateAsync(string username, string phoneNumber, CancellationToken cancellationToken)
    {
        await EnsureIndexesAsync(cancellationToken);
        var user = new UserRecord
        {
            Username = username.Trim(),
            UsernameNormalized = NormalizeUsername(username),
            PhoneNumber = phoneNumber,
            CreatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            await _users.InsertOneAsync(user, cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new UserConflictException("An account with that phone number or username already exists.");
        }

        return user;
    }
}

public sealed class UserRecord
{
    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Username { get; set; } = string.Empty;
    public string UsernameNormalized { get; set; } = string.Empty;
    public string PhoneNumber { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class UserConflictException(string message) : Exception(message);
