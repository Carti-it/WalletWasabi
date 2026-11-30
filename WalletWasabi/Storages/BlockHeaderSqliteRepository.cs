using Microsoft.Data.Sqlite;
using System.Diagnostics.CodeAnalysis;
using WalletWasabi.Blockchain.Blocks;

namespace WalletWasabi.Storages;

/// <summary>
/// SQLite-based storage for block headers.
/// </summary>
/// <remarks>The implementation is thread-safe because <see cref="SqliteConnection"/> are created per operation. The connection pool is used for efficiency.</remarks>
public class BlockHeaderSqliteRepository
{
	// Enough ancestors for MTP (11) and the 2016-block retarget lookback, with margin.
	private const int WindowSize = 2100;

	private readonly Network _network;
	private readonly SqliteConnectionFactory _connectionFactory;
	private readonly Lock _writeLock = new();

	public BlockHeaderSqliteRepository(Network network, SqliteConnectionFactory connectionFactory)
	{
		_network = network;
		_connectionFactory = connectionFactory;
	}

	public ChainedBlock? Tip { get => Volatile.Read(ref field); private set; }

	public ChainHeight Height => new((uint)(Tip?.Height ?? 0));

	/// <summary>Loads the tip (with its ancestor window) from SQLite. Call once at startup.</summary>
	public void LoadTip()
	{
		lock (_writeLock)
		{
			using var connection = _connectionFactory();
			var lastHeight = GetLastHeight(connection);
			Tip = lastHeight is { } h ? LoadWindow(connection, (uint)h, WindowSize) : null;
		}
	}

	public bool Contains(uint256 hash)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT 1 FROM block_header WHERE block_hash = $hash LIMIT 1";
		command.Parameters.AddWithValue("$hash", hash.ToBytes());
		return command.ExecuteScalar() is not null;
	}

	/// <param name="window">Number of blocks (the block itself plus ancestors) to link. Use 1 if you don't need <c>Previous</c>.</param>
	public ChainedBlock? GetBlock(uint256 hash, int window = WindowSize)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT block_height FROM block_header WHERE block_hash = $hash";
		command.Parameters.AddWithValue("$hash", hash.ToBytes());

		return command.ExecuteScalar() is long height
			? LoadWindow(connection, (uint)height, window)
			: null;
	}

	public ChainedBlock? GetBlock(uint height, int window = WindowSize)
	{
		using var connection = _connectionFactory();
		return LoadWindow(connection, height, window);
	}

	/// <summary>
	/// Makes <paramref name="newTip"/> the tip: removes stored rows that are not on its branch,
	/// appends the missing ones, all in one transaction, then refreshes the cached tip.
	/// </summary>
	public void SetTip(ChainedBlock newTip)
	{
		lock (_writeLock)
		{
			using var connection = _connectionFactory();
			using var transaction = connection.BeginTransaction();

			var storedTipHeight = GetLastHeight(connection) ?? -1;

			// Walk back from the new tip to the fork point (the first block already stored).
			var toStore = new Stack<ChainedBlock>();
			var cursor = newTip;
			while (cursor is not null)
			{
				// Blocks above the stored tip are new by definition, so no query is needed for them.
				if (cursor.Height <= storedTipHeight && IsStored(connection, cursor))
				{
					break;
				}

				toStore.Push(cursor);
				cursor = cursor.Previous;
			}

			// If we ran past the window without finding a stored block, replace from the oldest block we have.
			var forkHeight = cursor?.Height ?? (toStore.Peek().Height - 1);

			using (var delete = connection.CreateCommand())
			{
				delete.CommandText = "DELETE FROM block_header WHERE block_height > $height";
				delete.Parameters.AddWithValue("$height", forkHeight);
				delete.ExecuteNonQuery();
			}

			InsertMany(connection, toStore);
			transaction.Commit();

			// Re-materialize a bounded window so the in-memory graph does not grow with the chain.
			Tip = LoadWindow(connection, (uint)newTip.Height, WindowSize);
		}
	}

	/// <summary>Streams the blocks above <paramref name="fromHash"/> in ascending height order.</summary>
	internal IEnumerable<ChainedBlock> EnumerateAfter(uint256 fromHash)
	{
		var from = GetBlock(fromHash, window: 1);
		if (from is null)
		{
			yield break;
		}

		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * FROM block_header WHERE block_height > $height ORDER BY block_height";
		command.Parameters.AddWithValue("$height", from.Height);
		using var reader = command.ExecuteReader();

		var previous = from;
		while (reader.Read())
		{
			var row = ReadRow(reader);
			previous = new ChainedBlock(row.Header, row.Header.GetHash(), previous);
			yield return previous;
		}
	}

	private static long? GetLastHeight(SqliteConnection connection)
	{
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT MAX(block_height) FROM block_header";
		return command.ExecuteScalar() is long h ? h : null; // DBNull when the table is empty.
	}

	private static bool IsStored(SqliteConnection connection, ChainedBlock block)
	{
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT 1 FROM block_header WHERE block_height = $height AND block_hash = $hash LIMIT 1";
		command.Parameters.AddWithValue("$height", block.Height);
		command.Parameters.AddWithValue("$hash", block.HashBlock.ToBytes());
		return command.ExecuteScalar() is not null;
	}

	/// <summary>
	/// Loads up to <paramref name="size"/> blocks ending at <paramref name="endHeight"/>, linked via Previous.
	/// </summary>
	private ChainedBlock? LoadWindow(SqliteConnection connection, uint endHeight, int size)
	{
		var fromHeight = endHeight + 1 >= (uint)size ? endHeight + 1 - (uint)size : 0;

		using var command = connection.CreateCommand();
		command.CommandText = """
			SELECT * FROM block_header
			WHERE block_height BETWEEN $from AND $to
			ORDER BY block_height
			""";
		command.Parameters.AddWithValue("$from", fromHeight);
		command.Parameters.AddWithValue("$to", endHeight);
		using var reader = command.ExecuteReader();

		ChainedBlock? current = null;
		while (reader.Read())
		{
			var row = ReadRow(reader);
			var hash = row.Header.GetHash();

			if (current is null)
			{
				current = new ChainedBlock(row.Header, (int)row.Height);
			}
			else if (row.Header.HashPrevBlock == current.HashBlock)
			{
				current = new ChainedBlock(row.Header, hash, current);
			}
			else
			{
				throw new InvalidOperationException($"Gap in stored block headers at height {row.Height}.");
			}
		}

		return current is not null && current.Height == endHeight ? current : null;
	}

	/// <summary>
	/// Creates and opens a new pooled connection.
	/// </summary>
	public SqliteConnection CreateConnection()
		=> _connectionFactory();

	/// <summary>
	/// Returns all block headers with height ≥ than the given one.
	/// </summary>
	/// <param name="limit">If a maximum number is specified, the number of returned records is limited to this value.</param>
	public ImmutableArray<BlockHeaderAndHeight> FetchAll(uint fromHeight, int limit = -1)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();

		command.CommandText = "SELECT * FROM block_header WHERE block_height >= $block_height ORDER BY block_height LIMIT $limit";
		command.Parameters.AddWithValue("$block_height", fromHeight);
		command.Parameters.AddWithValue("$limit", limit);

		using var reader = command.ExecuteReader();

		var result = ImmutableArray.CreateBuilder<BlockHeaderAndHeight>();

		while (reader.Read())
		{
			var item = ReadRow(reader);
			result.Add(item);
		}

		return result.ToImmutable();
	}

	/// <summary>
	/// Tries to get the block header with the lowest height from the database table (i.e. a checkpoint).
	/// </summary>
	public bool TryGetFirst([NotNullWhen(true)] out BlockHeaderAndHeight? result)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * FROM block_header ORDER BY block_height ASC LIMIT 1";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			result = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		result = ReadRow(reader);
		return true;
	}

	/// <summary>
	/// Tries to get the block header with the highest height from the database table.
	/// </summary>
	public bool TryGetLast([NotNullWhen(true)] out BlockHeaderAndHeight? result)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "SELECT * FROM block_header ORDER BY block_height DESC LIMIT 1";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			result = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		result = ReadRow(reader);
		return true;
	}

	public ChainedBlock GetBlock(uint256 stopHash)
	{
		throw new NotImplementedException();
	}

	public ChainedBlock GetBlock(uint height)
	{
		throw new NotImplementedException();
	}

	/// <summary>
	/// Removes the block header with the highest height from the database table.
	/// </summary>
	public bool TryRemoveLast([NotNullWhen(true)] out BlockHeaderAndHeight? header)
	{
		using var connection = _connectionFactory();
		using var command = connection.CreateCommand();
		command.CommandText = "DELETE FROM block_header WHERE block_height = (SELECT MAX(block_height) FROM block_header) returning *";

		using var reader = command.ExecuteReader();

		if (!reader.Read())
		{
			header = null;
			return false;
		}

		// Stored block headers are considered to be valid.
		header = ReadRow(reader);
		return true;
	}	

	private BlockHeaderAndHeight ReadRow(SqliteDataReader reader)
	{
		var height = (uint)reader.GetInt64(0);

		var header = _network.Consensus.ConsensusFactory.CreateBlockHeader();
		header.Version = reader.GetInt32(2);
		header.HashPrevBlock = new uint256((byte[])reader["prev_block_hash"]);
		header.HashMerkleRoot = new uint256((byte[])reader["merkle_root"]);
		header.BlockTime = Utils.UnixTimeToDateTime((uint)reader.GetInt64(5));
		header.Bits = new Target((uint)reader.GetInt64(6));
		header.Nonce = (uint)reader.GetInt64(7);

		var blockHash = new uint256((byte[])reader["block_hash"]);

		if (blockHash != header.GetHash())
		{
			throw new InvalidOperationException("Invalid block hash detected.");
		}


		return new BlockHeaderAndHeight(height, header);
	}

	/// <summary>
	/// Append a new block header along with its blockchain height to the table.
	/// </summary>
	/// <returns><c>true</c> if a row was appended, <c>false</c> otherwise (even in case of an error).</returns>
	public bool TryAppend(BlockHeader header, uint height)
	{
		try
		{
			using var connection = _connectionFactory();
			return TryAppend(connection, header, height);
		}
		catch (SqliteException)
		{
			return false;
		}
	}

	public bool TryAppend(SqliteConnection connection, BlockHeader header, uint height)
	{
		try
		{
			using var insertCommand = connection.CreateCommand();
			insertCommand.CommandText = """
				INSERT INTO block_header (block_height, block_hash, version, prev_block_hash, merkle_root, epoch_block_time, bits, nonce)
				VALUES ($block_height, $block_hash, $version, $prev_block_hash, $merkle_root, $block_time, $bits, $nonce)
				""";

			insertCommand.Parameters.AddWithValue("$block_height", height);
			insertCommand.Parameters.AddWithValue("$block_hash", header.GetHash().ToBytes());
			insertCommand.Parameters.AddWithValue("$version", header.Version);
			insertCommand.Parameters.AddWithValue("$prev_block_hash", header.HashPrevBlock.ToBytes());
			insertCommand.Parameters.AddWithValue("$merkle_root", header.HashMerkleRoot.ToBytes());
			insertCommand.Parameters.AddWithValue("$block_time", (long)Utils.DateTimeToUnixTime(header.BlockTime));
			insertCommand.Parameters.AddWithValue("$bits", (long)(uint)header.Bits);
			insertCommand.Parameters.AddWithValue("$nonce", (long)header.Nonce);

			return insertCommand.ExecuteNonQuery() > 0;
		}
		catch (SqliteException)
		{
			return false;
		}
	}

	private static int InsertMany(SqliteConnection connection, IEnumerable<ChainedBlock> blocks)
	{
		using var command = connection.CreateCommand();
		command.CommandText = """
			INSERT INTO block_header (block_height, block_hash, version, prev_block_hash, merkle_root, epoch_block_time, bits, nonce)
			VALUES ($block_height, $block_hash, $version, $prev_block_hash, $merkle_root, $block_time, $bits, $nonce)
			""";

		var pHeight = command.Parameters.Add("$block_height", SqliteType.Integer);
		var pHash = command.Parameters.Add("$block_hash", SqliteType.Blob);
		var pVersion = command.Parameters.Add("$version", SqliteType.Integer);
		var pPrev = command.Parameters.Add("$prev_block_hash", SqliteType.Blob);
		var pMerkle = command.Parameters.Add("$merkle_root", SqliteType.Blob);
		var pTime = command.Parameters.Add("$block_time", SqliteType.Integer);
		var pBits = command.Parameters.Add("$bits", SqliteType.Integer);
		var pNonce = command.Parameters.Add("$nonce", SqliteType.Integer);

		command.Prepare();

		int count = 0;

		foreach (var block in blocks)
		{
			var header = block.Header;

			pHeight.Value = (long)block.Height;
			pHash.Value = block.HashBlock.ToBytes();
			pVersion.Value = (long)header.Version;
			pPrev.Value = header.HashPrevBlock.ToBytes();
			pMerkle.Value = header.HashMerkleRoot.ToBytes();
			pTime.Value = (long)Utils.DateTimeToUnixTime(header.BlockTime);
			pBits.Value = (long)(uint)header.Bits;
			pNonce.Value = (long)header.Nonce;

			count += command.ExecuteNonQuery();
		}

		return count;
	}

	/// <summary>
	/// Inserts many block headers atomically, in a single transaction, using one prepared command.
	/// </summary>
	/// <returns>Number of inserted rows, or <c>-1</c> on failure.</returns>
	public bool TryAppendMany(IEnumerable<ChainedBlock> blocks, out int count)
	{
		count = 0;
		try
		{
			using var connection = _connectionFactory();
			using var transaction = connection.BeginTransaction();
			count = InsertMany(connection, blocks);
			transaction.Commit();
			return true;
		}
		catch (SqliteException ex)
		{
			Logger.LogError("Failed to save block headers.", ex);
			return false;
		}
	}

	/// <summary>
	/// Clears the table.
	/// </summary>
	/// <returns><c>true</c> if at least one row was deleted, <c>false</c> otherwise.</returns>
	public bool Clear()
	{
		using var connection = _connectionFactory();
		using var createCommand = connection.CreateCommand();
		createCommand.CommandText = "DELETE FROM block_header";
		int affectedLines = createCommand.ExecuteNonQuery();

		return affectedLines > 0;
	}
}
