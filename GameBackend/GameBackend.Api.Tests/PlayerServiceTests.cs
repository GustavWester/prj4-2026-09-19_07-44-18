using GameBackend.Api.Data;
using GameBackend.Api.Services;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace GameBackend.Api.Tests.Services;

[TestFixture]
public class PlayerServiceTests
{
    private GameDbContext _db = null!;
    private PlayerService _playerService = null!;

    [SetUp]
    public void SetUp()
    {
        // Ny, tom database til hver test, så testene ikke påvirker hinanden
        var options = new DbContextOptionsBuilder<GameDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        _db = new GameDbContext(options);
        _playerService = new PlayerService(_db);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    private Task<Models.Player> Verify(int userId, string username, int gameId, string? email = null) =>
        _playerService.VerifyAsync(userId, username, gameId, email, CancellationToken.None);

    [Test]
    public async Task VerifyAsync_NewPlayer_CreatesPlayer()
    {
        var result = await Verify(1, "testspiller", 7, "test@example.com");

        var saved = await _db.Players.AsNoTracking().SingleAsync();
        Assert.That(saved.UserId, Is.EqualTo(1));
        Assert.That(saved.Username, Is.EqualTo("testspiller"));
        Assert.That(saved.GameId, Is.EqualTo(7));
        Assert.That(saved.Email, Is.EqualTo("test@example.com"));
        Assert.That(result.PlayerId, Is.EqualTo(saved.PlayerId));
    }

    [Test]
    public async Task VerifyAsync_ExistingPlayer_DoesNotCreateDuplicate()
    {
        var first = await Verify(1, "testspiller", 7);
        var second = await Verify(1, "testspiller", 7);

        Assert.That(await _db.Players.CountAsync(), Is.EqualTo(1));
        Assert.That(second.PlayerId, Is.EqualTo(first.PlayerId));
    }

    [Test]
    public async Task VerifyAsync_UsernameChangedOnWebsite_UpdatesUsername()
    {
        await Verify(1, "gammeltnavn", 7);
        await Verify(1, "nytnavn", 7);

        var saved = await _db.Players.AsNoTracking().SingleAsync();
        Assert.That(saved.Username, Is.EqualTo("nytnavn"));
    }

    [Test]
    public async Task VerifyAsync_EmailChangedOnWebsite_UpdatesEmail()
    {
        await Verify(1, "testspiller", 7, "gammel@example.com");
        await Verify(1, "testspiller", 7, "ny@example.com");

        var saved = await _db.Players.AsNoTracking().SingleAsync();
        Assert.That(saved.Email, Is.EqualTo("ny@example.com"));
    }

    [Test]
    public async Task VerifyAsync_NoEmail_KeepsExistingEmail()
    {
        await Verify(1, "testspiller", 7, "test@example.com");
        await Verify(1, "testspiller", 7, email: null);

        var saved = await _db.Players.AsNoTracking().SingleAsync();
        Assert.That(saved.Email, Is.EqualTo("test@example.com"));
    }

    [Test]
    public async Task VerifyAsync_SameUserDifferentGame_CreatesSeparatePlayer()
    {
        await Verify(1, "testspiller", 7);
        await Verify(1, "testspiller", 8);

        Assert.That(await _db.Players.CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task VerifyAsync_DifferentUsersSameGame_CreatesSeparatePlayers()
    {
        await Verify(1, "spiller1", 7);
        await Verify(2, "spiller2", 7);

        Assert.That(await _db.Players.CountAsync(), Is.EqualTo(2));
    }
}
