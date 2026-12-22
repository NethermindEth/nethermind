//! The state of a store as one file, and a store built from such a file: what state sync sends and installs.
//!
//! The file is `"ARKS"`, the byte `0x01`, then every row of GolemDB's `Cell` table in key order: `key length (u16 BE) ‖
//! key ‖ value length (u32 BE) ‖ value`. The cells are the whole state: a header's state root commits to them alone, and
//! GolemDB's tries and index are functions of them.

use std::collections::BTreeMap;
use std::fmt::Display;
use std::fs::File;
use std::io::{BufRead, BufReader, BufWriter, ErrorKind, Read, Seek, SeekFrom, Write};
use std::path::Path;
use std::sync::atomic::{AtomicI64, Ordering};

use alloy_primitives::{Address, B256};
use arkiv_golemdb::GolemDbConfig;
use golemdb_branch::{CommitId, ROOTS, Roots, read_head_state, write_head};
use golemdb_cells::{CELL_TRIE_PATH_BYTES, CellChange, CellKey, CellType, CellValue, Cells, Width, system, tables as cell_tables};
use golemdb_immutable_data::{
    ImmutableDataColumn, ImmutableDataCompression, ImmutableDataConfig, ImmutableDataKey, ImmutableDataRow, ImmutableDataSegment, ImmutableDataStorage,
};
use golemdb_index::{INDEX_TRIE_PATH_BYTES, Index, IndexTerm, PostingChange, tables as index_tables};
use golemdb_merkle::{Hash, HashProvider, Keccak256Hasher, RootRef};
use golemdb_storage::{ReadCursor, ReadTransaction, Store, Table, WriteTransaction};
use golemdb_storage_mdbx::{MdbxStore, MdbxWriteTransaction};

use crate::{Node, Status};

const MAGIC: [u8; 5] = *b"ARKS\x01";
const BUFFER: usize = 1 << 20;

/// Changes applied at once. The host's stop is seen between two batches, so one must take well under a second.
const BATCH: usize = 16_384;
/// Bytes of cells applied at once, for the same reason.
const BATCH_BYTES: usize = 16 << 20;
/// Batches per write transaction. `Cell` and `Index` are not in the order of the tries, so each transaction writes much
/// of them to the disk again. Tests are to take several transactions.
const BATCHES: usize = if cfg!(test) { 2 } else { 16 };
/// Rows held in memory to be sorted, a few hundred bytes each. A state with more of them is read once for each part;
/// tests are to take several parts too.
const SORTED_ROWS: u64 = if cfg!(test) { 10_000 } else { 3_000_000 };
/// The longest row of the records that are sorted before the root is known to be right: `#roots` holds two hashes under
/// a number, `#recordKeys` a number under a hash.
const SORTED_ROW_BYTES: u64 = 128;

/// The tables of the state: the cells and what GolemDB derives from them. Without its row in `Roots` a head does not open.
const STATE: [Table; 8] = [
    ROOTS,
    cell_tables::CELL,
    cell_tables::CELL_TRIE.table(),
    index_tables::INDEX,
    index_tables::INDEX_TRIE.table(),
    index_tables::BITMAP_TRIE.table(),
    index_tables::BITMAP_CONTAINER.table(),
    Table("Stale"),
];

type Failure = (Status, String);
type StateRoot = RootRef<CELL_TRIE_PATH_BYTES>;
type IndexRoot = RootRef<INDEX_TRIE_PATH_BYTES>;

fn internal(error: impl Display) -> Failure {
    (Status::Internal, error.to_string())
}

fn refused(reason: impl Display) -> Failure {
    (Status::BadInput, format!("the state file is refused: {reason}"))
}

/// The two values a host shares with a running export or import: it asks to stop through the first, and reads the rows
/// done so far from the second.
#[derive(Clone, Copy, Default)]
pub struct Control<'a>(Option<&'a [AtomicI64; 2]>);

impl<'a> Control<'a> {
    pub fn new(values: &'a [AtomicI64; 2]) -> Self {
        Self(Some(values))
    }

    /// # Safety
    /// `values` is null, or points to two values that outlive `'a` and are accessed only atomically meanwhile.
    pub unsafe fn from_ptr(values: *mut i64) -> Self {
        Self(unsafe { values.cast::<[AtomicI64; 2]>().as_ref() })
    }

    fn check(self) -> Result<(), Failure> {
        match self.0 {
            Some([stop, _]) if stop.load(Ordering::Relaxed) != 0 => Err((Status::Cancelled, "stopped by the host".into())),
            _ => Ok(()),
        }
    }

    fn done(self, rows: usize) -> Result<(), Failure> {
        if let Some([_, done]) = self.0 {
            done.fetch_add(rows as i64, Ordering::Relaxed);
        }
        self.check()
    }
}

/// Write the state of the store in `dir`, which nothing else has open, to the new file `path`. See
/// [`crate::arkiv_export_state`].
pub fn export(dir: &Path, path: &Path, control: Control) -> Result<Vec<u8>, Failure> {
    // Opening would create a store in a directory without one.
    if !dir.join("mdbx.dat").is_file() {
        return Err(internal(format!("there is no store in {}", dir.display())));
    }
    let store = MdbxStore::open(dir).map_err(internal)?;
    let tx = store.begin_read().map_err(internal)?;
    let head = read_head_state(&tx).map_err(internal)?;
    let mut file = BufWriter::with_capacity(BUFFER, File::create_new(path).map_err(internal)?);
    file.write_all(&MAGIC).map_err(internal)?;
    let (mut rows, mut bytes) = (0u64, MAGIC.len() as u64);
    let mut cells = tx.cursor(cell_tables::CELL, b"").map_err(internal)?;
    while let Some((key, value)) = cells.next().map_err(internal)? {
        control.done(1)?;
        let key_len = u16::try_from(key.len()).map_err(internal)?.to_be_bytes();
        let value_len = u32::try_from(value.len()).map_err(internal)?.to_be_bytes();
        for part in [&key_len[..], &key, &value_len, &value] {
            file.write_all(part).map_err(internal)?;
            bytes += part.len() as u64;
        }
        rows += 1;
    }
    file.into_inner().map_err(internal)?.sync_all().map_err(internal)?;
    Ok([&head.commit_id.get().to_le_bytes()[..], &head.state_root, &rows.to_le_bytes(), &bytes.to_le_bytes()].concat())
}

/// Create in `dir` the store of `genesis` with the state in the file `path`, whose root must be `state_root`, as block
/// `block` left it. See [`crate::arkiv_import_state`].
///
/// GolemDB creates the store itself, at genesis: its format rows, its identity and the tagged commits 0 and 1 are its
/// own. The state then replaces genesis', the root is compared, and the last transaction publishes the head. Until that
/// one the head has no roots, and a directory in that state does not open.
pub fn import(genesis: &str, path: &Path, dir: &Path, block: B256, state_root: B256, control: Control) -> Result<Vec<u8>, Failure> {
    let file = File::open(path).map_err(|e| internal(format!("{}: {e}", path.display())))?;
    if dir.read_dir().is_ok_and(|mut entries| entries.next().is_some()) {
        return Err(internal(format!("{} is not empty", dir.display())));
    }
    let node = Node::open(genesis, Some(dir)).map_err(crate::internal)?;
    let config = crate::golemdb_config(&node.spec).map_err(crate::internal)?;
    drop(node);
    let store = MdbxStore::open(dir).map_err(internal)?;
    clear(&store, &STATE)?;

    let import = Import { max_value: 1 + config.genesis.cell_limits.max_bytes_len as usize, store, file: &file, control };
    let survey = import.survey()?;
    let state = import.put_cells(&survey)?;
    let root = B256::from(state.hash(&Keccak256Hasher));
    if root != state_root {
        return Err(refused(format!("its root is {root}, not {state_root}")));
    }
    let index = import.put_index(&survey)?;
    import.publish(survey.commit, &Roots { state, index }, block, &config, dir)?;

    let accounts = import.accounts(&survey)?;
    drop(import);
    let output = read_accounts(genesis, dir, (survey.commit, block, state_root, block), &accounts, control);
    if output.is_err() {
        // The head is published by now, so its roots go again.
        MdbxStore::open(dir).map_err(internal).and_then(|store| clear(&store, &[ROOTS]))?;
    }
    output
}

/// Delete every row of `tables`, of which a store this new has few.
fn clear(store: &MdbxStore, tables: &[Table]) -> Result<(), Failure> {
    let mut tx = store.begin_write().map_err(internal)?;
    for &table in tables {
        let mut keys = Vec::new();
        let mut rows = tx.cursor(table, b"").map_err(internal)?;
        while let Some((key, _)) = rows.next().map_err(internal)? {
            keys.push(key);
        }
        drop(rows);
        for key in keys {
            tx.delete(table, &key).map_err(internal)?;
        }
    }
    tx.commit().map_err(internal)
}

/// Open the finished store, check its head, and read the accounts out: `commit (8 LE)`, then each account's
/// `address (20) ‖ balance (32 BE) ‖ nonce (8 LE)`.
fn read_accounts(genesis: &str, dir: &Path, expected: (u64, B256, B256, B256), addresses: &[Address], control: Control) -> Result<Vec<u8>, Failure> {
    let node = Node::open(genesis, Some(dir)).map_err(crate::internal)?;
    let (commit, block, root, tag) = node.head_and_tag().map_err(crate::internal)?;
    if (commit, block, root, tag) != expected {
        return Err(internal(format!("the new store's head is {commit}, {tag}, {root}")));
    }
    let mut out = commit.to_le_bytes().to_vec();
    for &address in addresses {
        control.done(1)?;
        if let Some((balance, nonce)) = node.account(commit, address)? {
            out.extend_from_slice(address.as_slice());
            out.extend_from_slice(&balance.to_be_bytes::<32>());
            out.extend_from_slice(&nonce.to_le_bytes());
        }
    }
    Ok(out)
}

/// Rows of the file that follow each other.
#[derive(Clone, Copy, Default)]
struct Section {
    offset: u64,
    rows: u64,
}

/// What the first reading of the file finds. All of the file is well formed once there is one.
struct Survey {
    /// The commit that left the state: GolemDB writes the roots of commit `n` as a cell of commit `n + 1`.
    commit: u64,
    /// The cells of `#roots`, of `#recordKeys`, of the records before them and of the records after them.
    roots: Section,
    record_keys: Section,
    before: Section,
    after: Section,
    /// Index entries: one per attribute.
    postings: u64,
}

struct Import<'a> {
    store: MdbxStore,
    file: &'a File,
    max_value: usize,
    control: Control<'a>,
}

impl Import<'_> {
    fn survey(&self) -> Result<Survey, Failure> {
        let mut survey = Survey { commit: 0, roots: Section::default(), record_keys: Section::default(), before: Section::default(), after: Section::default(), postings: 0 };
        let mut rows = self.rows(Section { offset: 0, rows: u64::MAX })?;
        rows.magic()?;
        let mut offset = rows.offset;
        while let Some((key, value)) = rows.next()? {
            let record = key.record_id();
            let section = match record {
                id if id == system::ROOTS.id => &mut survey.roots,
                id if id == system::RECORD_KEYS.id => &mut survey.record_keys,
                id if id < system::ROOTS.id => &mut survey.before,
                _ => &mut survey.after,
            };
            if section.rows == 0 {
                section.offset = offset;
            }
            section.rows += 1;
            survey.postings += u64::from(value.is_indexable());
            if record == system::ROOTS.id
                && let Ok(commit) = <[u8; 8]>::try_from(key.name().as_bytes())
            {
                survey.commit = u64::from_be_bytes(commit).checked_add(1).ok_or_else(|| refused("its commit numbers are used up"))?;
            }
            if (record == system::ROOTS.id || record == system::RECORD_KEYS.id) && rows.offset - offset > SORTED_ROW_BYTES {
                return Err(refused(format!("a row of record {record} is over {SORTED_ROW_BYTES} bytes")));
            }
            offset = rows.offset;
        }
        if survey.commit == 0 {
            return Err(refused("it has no roots of an earlier commit"));
        }
        Ok(survey)
    }

    /// The rows of `section`, from the start of a row on.
    fn rows(&self, section: Section) -> Result<Rows<'_>, Failure> {
        let mut file = BufReader::with_capacity(BUFFER, self.file);
        file.seek(SeekFrom::Start(section.offset)).map_err(internal)?;
        Ok(Rows { file, offset: section.offset, left: section.rows, last: Vec::new(), max_key: self.store.max_key_size(), max_value: self.max_value, control: self.control })
    }

    /// Put every cell and build the state trie, a batch of neighbouring leaves at a time: a batch writes every branch
    /// over its leaves again. A leaf sits at `record id ‖ hash of the cell's key`, so the file's order does for the small
    /// records, but not for `#roots` and `#recordKeys`, which grow with the chain.
    fn put_cells(&self, survey: &Survey) -> Result<StateRoot, Failure> {
        let mut root = self.put_in_order(survey.commit, RootRef::Empty, self.cells(survey.before)?)?;
        for section in [survey.roots, survey.record_keys] {
            let parts = section.rows.div_ceil(SORTED_ROWS);
            for part in 0..parts {
                let mut sorted = Vec::new();
                for cell in self.cells(section)? {
                    let (key, value) = cell?;
                    let hash = Keccak256Hasher.hash(&key.encode());
                    if part_of(&hash, parts) == part {
                        sorted.push((hash, key, value));
                    }
                }
                sorted.sort_unstable_by_key(|cell| cell.0);
                root = self.put_in_order(survey.commit, root, sorted.into_iter().map(|(_, key, value)| Ok((key, value))))?;
            }
        }
        self.put_in_order(survey.commit, root, self.cells(survey.after)?)
    }

    fn cells(&self, section: Section) -> Result<impl Iterator<Item = Result<(CellKey, CellValue), Failure>>, Failure> {
        let mut rows = self.rows(section)?;
        Ok(std::iter::from_fn(move || rows.next().transpose()))
    }

    fn put_in_order(&self, commit: u64, mut root: StateRoot, cells: impl Iterator<Item = Result<(CellKey, CellValue), Failure>>) -> Result<StateRoot, Failure> {
        let size = |(_, value): &(CellKey, CellValue)| value.encoded_bytes().len();
        self.in_batches(cells, size, |tx, batch| {
            let batch = batch.into_iter().map(|(key, value)| CellChange::Put { key, value });
            root = Cells::new(&Keccak256Hasher).apply(tx, commit, root, batch).map_err(internal)?.root;
            Ok(())
        })?;
        Ok(root)
    }

    fn in_batches<T>(
        &self,
        changes: impl Iterator<Item = Result<T, Failure>>,
        size: impl Fn(&T) -> usize,
        mut apply: impl FnMut(&mut MdbxWriteTransaction<'_>, Vec<T>) -> Result<(), Failure>,
    ) -> Result<(), Failure> {
        let mut changes = changes.peekable();
        while changes.peek().is_some() {
            let mut tx = self.store.begin_write().map_err(internal)?;
            for _ in 0..BATCHES {
                let (mut batch, mut bytes) = (Vec::new(), 0);
                while batch.len() < BATCH
                    && bytes < BATCH_BYTES
                    && let Some(change) = changes.next().transpose()?
                {
                    bytes += size(&change);
                    batch.push(change);
                }
                let rows = batch.len();
                apply(&mut tx, batch)?;
                self.control.done(rows)?;
            }
            tx.commit().map_err(internal)?;
        }
        Ok(())
    }

    /// Index every attribute under its name and value, as a seal does, in the order of the index trie's leaves.
    fn put_index(&self, survey: &Survey) -> Result<IndexRoot, Failure> {
        let mut root = RootRef::Empty;
        let parts = survey.postings.div_ceil(SORTED_ROWS);
        for part in 0..parts {
            let mut terms: BTreeMap<(Hash, IndexTerm), Vec<u64>> = BTreeMap::new();
            let mut rows = self.rows(survey.after)?;
            while let Some((key, value)) = rows.next()? {
                if !value.is_indexable() {
                    continue;
                }
                let term = IndexTerm::from_cell_name(key.name(), value.as_view()).map_err(refused)?;
                let path = term.routing_path(&Keccak256Hasher);
                if part_of(&path, parts) == part {
                    terms.entry((path, term)).or_default().push(key.record_id());
                }
            }
            let postings = terms.into_iter().flat_map(|((_, term), records)| records.into_iter().map(move |record_id| Ok(PostingChange::Add { term: term.clone(), record_id })));
            self.in_batches(postings, |_| 0, |tx, batch| {
                root = Index::new(&Keccak256Hasher).apply(tx, survey.commit, root, batch).map_err(internal)?.root;
                Ok(())
            })?;
        }
        Ok(root)
    }

    /// Make `commit` the head, tagged with `block` as `arkiv-golemdb` tags the commit of a block.
    fn publish(&self, commit: u64, roots: &Roots, block: B256, config: &GolemDbConfig, dir: &Path) -> Result<(), Failure> {
        self.control.check()?;
        let mut tx = self.store.begin_write().map_err(internal)?;
        let head = write_head(&mut tx, CommitId::new(commit), roots, &Keccak256Hasher).map_err(internal)?;
        let genesis_id = tx.get(Table("Superblock"), b"genesis_id").map_err(internal)?.unwrap_or_default();
        let genesis_id = genesis_id.try_into().map_err(|_| internal("the new store has no genesis id"))?;
        let mut storage = ImmutableDataStorage::open(immutable_data(config), genesis_id, dir.join("immutable-data")).map_err(internal)?;
        let row = ImmutableDataRow::new(vec![CellValue::from_u64(commit), CellValue::from_bytes(block.as_slice()), CellValue::from_bytes32(head.state_root)]);
        let ordinal = storage.append(TAGS, commit, &row).map_err(internal)?;
        storage.sync().map_err(internal)?;
        storage.bind_key(&mut tx, TAGS, ImmutableDataKey(block.0), ordinal).map_err(internal)?;
        storage.record_commit_range(&mut tx, TAGS, commit, ordinal..ordinal + 1).map_err(internal)?;
        tx.commit().map_err(internal)
    }

    /// The accounts among the records: `#recordKeys` names every record's key, and an account's is its address after
    /// twelve zero bytes.
    fn accounts(&self, survey: &Survey) -> Result<Vec<Address>, Failure> {
        let mut accounts = Vec::new();
        let mut rows = self.rows(survey.record_keys)?;
        while let Some((key, _)) = rows.next()? {
            if let Ok(name) = <[u8; 32]>::try_from(key.name().as_bytes())
                && name[..12] == [0; 12]
            {
                accounts.push(Address::from_slice(&name[12..]));
            }
        }
        Ok(accounts)
    }
}

/// Which of `parts` equal ranges of hashes `hash` is in.
fn part_of(hash: &Hash, parts: u64) -> u64 {
    let start = u64::from_be_bytes(hash[..8].try_into().expect("a hash has 32 bytes"));
    ((u128::from(start) * u128::from(parts)) >> 64) as u64
}

const TAGS: &str = "commit_tags";

/// The immutable segments `arkiv-golemdb` declares, which it does not export: the host's as LZ4 byte columns, and its own
/// `commit_tags`. The store refuses to open when they are not the ones it was created with.
fn immutable_data(config: &GolemDbConfig) -> ImmutableDataConfig {
    let host = config.segments.iter().map(|segment| ImmutableDataSegment {
        name: segment.name.clone(),
        columns: (0..segment.columns).map(|column| ImmutableDataColumn::new(format!("c{column}"))).collect(),
        compression: ImmutableDataCompression::Lz4,
    });
    let tags = ImmutableDataSegment {
        name: TAGS.into(),
        columns: vec![
            ImmutableDataColumn::new("commit").with_type(CellType::Uint(Width::W8)),
            ImmutableDataColumn::new("tag"),
            ImmutableDataColumn::new("state_root").with_type(CellType::FixedBytes(Width::W32)),
        ],
        compression: ImmutableDataCompression::None,
    };
    ImmutableDataConfig::new(500_000, host.chain([tags]).collect())
}

/// A reading of some rows of the file, checked against its format.
struct Rows<'a> {
    file: BufReader<&'a File>,
    offset: u64,
    left: u64,
    last: Vec<u8>,
    max_key: usize,
    max_value: usize,
    control: Control<'a>,
}

impl Rows<'_> {
    fn magic(&mut self) -> Result<(), Failure> {
        match self.bytes(MAGIC.len(), MAGIC.len())? == MAGIC {
            true => Ok(()),
            false => Err(refused("it does not start as one of version 1")),
        }
    }

    fn next(&mut self) -> Result<Option<(CellKey, CellValue)>, Failure> {
        if self.left == 0 || self.file.fill_buf().map_err(internal)?.is_empty() {
            return Ok(None);
        }
        self.left -= 1;
        self.control.done(1)?;
        let key_len = u16::from_be_bytes(self.bytes(2, 2)?.try_into().expect("two bytes"));
        let key = self.bytes(key_len.into(), self.max_key)?;
        let value_len = u32::from_be_bytes(self.bytes(4, 4)?.try_into().expect("four bytes"));
        let value = self.bytes(value_len as usize, self.max_value)?;
        if key <= self.last {
            return Err(refused("its rows are not in key order"));
        }
        let cell = (CellKey::decode(&key).map_err(refused)?, CellValue::parse(value).map_err(refused)?);
        self.last = key;
        Ok(Some(cell))
    }

    fn bytes(&mut self, len: usize, max: usize) -> Result<Vec<u8>, Failure> {
        if len > max {
            return Err(refused(format!("a row has a field of {len} bytes, over the limit of {max}")));
        }
        let mut bytes = vec![0; len];
        self.file.read_exact(&mut bytes).map_err(|e| match e.kind() {
            ErrorKind::UnexpectedEof => refused("it ends inside a row"),
            _ => internal(e),
        })?;
        self.offset += len as u64;
        Ok(bytes)
    }
}
