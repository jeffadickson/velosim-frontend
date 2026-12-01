//! In-memory UHDM object graph with VPI-compatible accessors and wire-compatible
//! Cap'n Proto `.uhdm` binary loader and serializer.

use std::collections::{BTreeMap, HashMap};
use std::fs;
use std::path::Path;

use super::capnp_wire::{CapnpMessageReader, CapnpMessageWriter, CapnpStruct, StructHandle};
use super::schema::{
    self, UhdmClassSpec, UhdmFieldKind, ANY_DATA_WORDS, ANY_POINTER_COUNT, ANY_UHDM_ID_BYTE_OFFSET,
    ANY_VPI_COLUMN_NO_BYTE_OFFSET, ANY_VPI_END_COLUMN_NO_BYTE_OFFSET,
    ANY_VPI_END_LINE_NO_BYTE_OFFSET, ANY_VPI_FILE_BYTE_OFFSET, ANY_VPI_LINE_NO_BYTE_OFFSET,
    ANY_VPI_PARENT_PTR_SLOT, OBJ_INDEX_BYTE_OFFSET, OBJ_INDEX_DATA_WORDS,
    OBJ_INDEX_POINTER_COUNT, OBJ_TYPE_BYTE_OFFSET, ROOT_DATA_WORDS, ROOT_DESIGNS_POINTER_SLOT,
    ROOT_POINTER_COUNT, ROOT_SYMBOLS_POINTER_SLOT,
};
use super::vpi::{
    UhdmObjectType, FORMAT_VERSION, VPI_COLUMN_NO, VPI_END_COLUMN_NO, VPI_END_LINE_NO, VPI_FILE,
    VPI_LINE_NO, VPI_PARENT, VPI_TYPE,
};

const BAD_SYMBOL: &str = "@@BAD_SYMBOL@@";

/// Handle to a node stored inside a `UhdmDatabase`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct UhdmNodeId(pub usize);

#[derive(Debug, Clone)]
pub enum UhdmFieldValue {
    Bool(bool),
    Int64(i64),
    UInt64(u64),
    UInt32(u32),
    UInt16(u16),
    Str(String),
    Ref(UhdmNodeId),
    List(Vec<UhdmNodeId>),
}

/// One UHDM node in the in-memory object graph.
#[derive(Debug, Clone)]
pub struct UhdmNode {
    pub id: UhdmNodeId,
    pub spec: &'static UhdmClassSpec,
    pub uhdm_id: u64,
    pub factory_index: u64,
    pub parent: Option<UhdmNodeId>,
    pub file: String,
    pub line_no: u32,
    pub end_line_no: u32,
    pub column_no: u16,
    pub end_column_no: u16,
    /// Compact flat list of ((class_id, field_index), value) — avoids per-node SipHash overhead.
    fields: Vec<((u16, u16), UhdmFieldValue)>,
}

impl UhdmNode {
    pub fn object_type(&self) -> UhdmObjectType {
        UhdmObjectType::from_u32(self.spec.uhdm_type).expect("valid concrete UhdmClassSpec")
    }

    pub fn vpi_type(&self) -> i32 {
        self.spec.vpi_type
    }

    pub fn uhdm_type(&self) -> u32 {
        self.spec.uhdm_type
    }

    pub fn class_name(&self) -> &'static str {
        self.spec.name
    }

    #[inline]
    fn field_get(&self, cid: usize, idx: usize) -> Option<&UhdmFieldValue> {
        let key = (cid as u16, idx as u16);
        for (k, v) in &self.fields {
            if *k == key {
                return Some(v);
            }
        }
        None
    }

    #[inline]
    fn field_set(&mut self, cid: usize, idx: usize, val: UhdmFieldValue) {
        let key = (cid as u16, idx as u16);
        for (k, v) in &mut self.fields {
            if *k == key {
                *v = val;
                return;
            }
        }
        self.fields.push((key, val));
    }

    #[inline]
    fn field_push_list(&mut self, cid: usize, idx: usize, target: UhdmNodeId) {
        let key = (cid as u16, idx as u16);
        for (k, v) in &mut self.fields {
            if *k == key {
                if let UhdmFieldValue::List(vec) = v {
                    vec.push(target);
                }
                return;
            }
        }
        self.fields.push((key, UhdmFieldValue::List(vec![target])));
    }

    fn resolve_field(&self, name: &str) -> Option<(usize, usize, &'static schema::UhdmFieldSpec)> {
        for &cid in self.spec.chain_ids {
            if let Some(c) = schema::by_class_id(cid) {
                if let Some(idx) = c.find_field_index(name) {
                    return Some((c.class_id, idx, &c.fields[idx]));
                }
            }
        }
        None
    }

    fn resolve_vpi_prop(&self, vpi_prop: i32) -> Option<(usize, usize, &'static schema::UhdmFieldSpec)> {
        for &cid in self.spec.chain_ids {
            if let Some(c) = schema::by_class_id(cid) {
                if let Some(idx) = c.find_vpi_prop_field(vpi_prop) {
                    return Some((c.class_id, idx, &c.fields[idx]));
                }
            }
        }
        None
    }

    fn resolve_vpi_rel(&self, vpi_rel: i32) -> Option<(usize, isize, isize)> {
        for &cid in self.spec.chain_ids {
            if let Some(c) = schema::by_class_id(cid) {
                if let Some((s, v)) = c.find_vpi_rel(vpi_rel) {
                    return Some((c.class_id, s, v));
                }
            }
        }
        None
    }

    pub fn set_string(&mut self, name: &str, value: impl Into<String>) {
        if let Some((cid, idx, _)) = self.resolve_field(name) {
            self.field_set(cid, idx, UhdmFieldValue::Str(value.into()));
        }
    }

    pub fn set_bool(&mut self, name: &str, value: bool) {
        if let Some((cid, idx, _)) = self.resolve_field(name) {
            self.field_set(cid, idx, UhdmFieldValue::Bool(value));
        }
    }

    pub fn set_int(&mut self, name: &str, value: i64) {
        if let Some((cid, idx, f)) = self.resolve_field(name) {
            let v = match f.kind {
                UhdmFieldKind::Bool => UhdmFieldValue::Bool(value != 0),
                UhdmFieldKind::Int64 => UhdmFieldValue::Int64(value),
                UhdmFieldKind::UInt64 => UhdmFieldValue::UInt64(value as u64),
                UhdmFieldKind::UInt32 => UhdmFieldValue::UInt32(value as u32),
                UhdmFieldKind::UInt16 => UhdmFieldValue::UInt16(value as u16),
                _ => UhdmFieldValue::Int64(value),
            };
            self.field_set(cid, idx, v);
        }
    }

    pub fn set_u64(&mut self, name: &str, value: u64) {
        if let Some((cid, idx, f)) = self.resolve_field(name) {
            let v = match f.kind {
                UhdmFieldKind::Int64 => UhdmFieldValue::Int64(value as i64),
                UhdmFieldKind::UInt32 => UhdmFieldValue::UInt32(value as u32),
                UhdmFieldKind::UInt16 => UhdmFieldValue::UInt16(value as u16),
                _ => UhdmFieldValue::UInt64(value),
            };
            self.field_set(cid, idx, v);
        }
    }

    pub fn set_ref(&mut self, name: &str, target: UhdmNodeId) {
        if let Some((cid, idx, _)) = self.resolve_field(name) {
            self.field_set(cid, idx, UhdmFieldValue::Ref(target));
        }
    }

    pub fn add_list_ref(&mut self, name: &str, target: UhdmNodeId) {
        if let Some((cid, idx, _)) = self.resolve_field(name) {
            self.field_push_list(cid, idx, target);
        }
    }

    pub fn get_field(&self, name: &str) -> Option<&UhdmFieldValue> {
        let (cid, idx, _) = self.resolve_field(name)?;
        self.field_get(cid, idx)
    }

    pub fn get_string_field(&self, name: &str) -> Option<&str> {
        match self.get_field(name)? {
            UhdmFieldValue::Str(s) => Some(s.as_str()),
            _ => None,
        }
    }

    pub fn get_int_field(&self, name: &str) -> Option<i64> {
        match self.get_field(name)? {
            UhdmFieldValue::Int64(v) => Some(*v),
            UhdmFieldValue::UInt64(v) => Some(*v as i64),
            UhdmFieldValue::UInt32(v) => Some(*v as i64),
            UhdmFieldValue::UInt16(v) => Some(*v as i64),
            UhdmFieldValue::Bool(v) => Some(if *v { 1 } else { 0 }),
            _ => None,
        }
    }

    pub fn get_bool_field(&self, name: &str) -> bool {
        match self.get_field(name) {
            Some(UhdmFieldValue::Bool(v)) => *v,
            Some(UhdmFieldValue::Int64(v)) => *v != 0,
            _ => false,
        }
    }

    pub fn get_ref_field(&self, name: &str) -> Option<UhdmNodeId> {
        match self.get_field(name)? {
            UhdmFieldValue::Ref(id) => Some(*id),
            _ => None,
        }
    }

    pub fn get_list_field(&self, name: &str) -> &[UhdmNodeId] {
        match self.get_field(name) {
            Some(UhdmFieldValue::List(v)) => v.as_slice(),
            _ => &[],
        }
    }

    // VPI-compatible accessors
    pub fn get_string(&self, vpi_prop: i32) -> Option<&str> {
        if vpi_prop == VPI_FILE {
            return (!self.file.is_empty()).then_some(self.file.as_str());
        }
        let (cid, idx, _) = self.resolve_vpi_prop(vpi_prop)?;
        match self.field_get(cid, idx)? {
            UhdmFieldValue::Str(s) => Some(s.as_str()),
            _ => None,
        }
    }

    pub fn get_int(&self, vpi_prop: i32) -> Option<i64> {
        match vpi_prop {
            VPI_TYPE => return Some(self.spec.vpi_type as i64),
            VPI_LINE_NO => return Some(self.line_no as i64),
            VPI_END_LINE_NO => return Some(self.end_line_no as i64),
            VPI_COLUMN_NO => return Some(self.column_no as i64),
            VPI_END_COLUMN_NO => return Some(self.end_column_no as i64),
            _ => {}
        }
        let (cid, idx, _) = self.resolve_vpi_prop(vpi_prop)?;
        match self.field_get(cid, idx)? {
            UhdmFieldValue::Int64(v) => Some(*v),
            UhdmFieldValue::UInt64(v) => Some(*v as i64),
            UhdmFieldValue::UInt32(v) => Some(*v as i64),
            UhdmFieldValue::UInt16(v) => Some(*v as i64),
            UhdmFieldValue::Bool(v) => Some(if *v { 1 } else { 0 }),
            _ => None,
        }
    }

    pub fn get_bool(&self, vpi_prop: i32) -> bool {
        self.get_int(vpi_prop).unwrap_or(0) != 0
    }

    pub fn one(&self, vpi_rel: i32) -> Option<UhdmNodeId> {
        if vpi_rel == VPI_PARENT {
            return self.parent;
        }
        let (cid, single, _) = self.resolve_vpi_rel(vpi_rel)?;
        if single < 0 {
            return None;
        }
        match self.field_get(cid, single as usize)? {
            UhdmFieldValue::Ref(id) => Some(*id),
            _ => None,
        }
    }

    pub fn many(&self, vpi_rel: i32) -> &[UhdmNodeId] {
        let Some((cid, _, vec_idx)) = self.resolve_vpi_rel(vpi_rel) else {
            return &[];
        };
        if vec_idx < 0 {
            return &[];
        }
        match self.field_get(cid, vec_idx as usize) {
            Some(UhdmFieldValue::List(v)) => v.as_slice(),
            _ => &[],
        }
    }
}

/// Complete UHDM object database (arena of nodes + design roots + `.uhdm` Cap'n Proto I/O).
#[derive(Debug, Default)]
pub struct UhdmDatabase {
    pub version: u32,
    pub object_id: u64,
    nodes: Vec<UhdmNode>,
    designs: Vec<UhdmNodeId>,
    factories: BTreeMap<u32, Vec<UhdmNodeId>>,
    next_uhdm_id: u64,
    elaboration_errors: Vec<String>,
}

impl UhdmDatabase {
    pub fn new() -> Self {
        Self {
            version: FORMAT_VERSION,
            object_id: 0,
            nodes: Vec::new(),
            designs: Vec::new(),
            factories: BTreeMap::new(),
            next_uhdm_id: 1,
            elaboration_errors: Vec::new(),
        }
    }

    pub fn add_elaboration_error(&mut self, msg: String) {
        self.elaboration_errors.push(msg);
    }

    pub fn elaboration_errors(&self) -> &[String] {
        &self.elaboration_errors
    }

    pub fn node_count(&self) -> usize {
        self.nodes.len()
    }

    pub fn designs(&self) -> &[UhdmNodeId] {
        &self.designs
    }

    pub fn add_design(&mut self, design: UhdmNodeId) {
        self.designs.push(design);
    }

    pub fn node(&self, id: UhdmNodeId) -> &UhdmNode {
        &self.nodes[id.0]
    }

    pub fn node_mut(&mut self, id: UhdmNodeId) -> &mut UhdmNode {
        &mut self.nodes[id.0]
    }

    pub fn all_nodes(&self) -> &[UhdmNode] {
        &self.nodes
    }

    pub fn create(&mut self, obj_type: UhdmObjectType) -> UhdmNodeId {
        let spec = schema::get_by_object_type(obj_type);
        let id = UhdmNodeId(self.nodes.len());
        let uhdm_id = self.next_uhdm_id;
        self.next_uhdm_id += 1;
        let bucket = self.factories.entry(spec.uhdm_type).or_default();
        let factory_index = (bucket.len() + 1) as u64; // 1-based Cap'n Proto factory index
        bucket.push(id);
        self.nodes.push(UhdmNode {
            id,
            spec,
            uhdm_id,
            factory_index,
            parent: None,
            file: String::new(),
            line_no: 0,
            end_line_no: 0,
            column_no: 0,
            end_column_no: 0,
            fields: Vec::new(),
        });
        self.object_id = self.next_uhdm_id;
        id
    }

    /// Serializes this database to standard packed Cap'n Proto `.uhdm` bytes.
    pub fn to_packed_bytes(&self) -> Vec<u8> {
        // 1. Build symbol table (index 0 = "@@BAD_SYMBOL@@", matching chipsalliance/UHDM & VeloSim)
        let mut symbols: Vec<String> = vec![BAD_SYMBOL.to_string()];
        let mut sym_map: HashMap<String, u64> = HashMap::new();
        sym_map.insert(BAD_SYMBOL.to_string(), 0);
        // Pre-intern all strings in deterministic node order
        {
            let mut intern = |s: &str| -> u64 {
                if s.is_empty() {
                    return 0;
                }
                if let Some(&id) = sym_map.get(s) {
                    return id;
                }
                let id = symbols.len() as u64;
                symbols.push(s.to_string());
                sym_map.insert(s.to_string(), id);
                id
            };
            for n in &self.nodes {
                if !n.file.is_empty() {
                    intern(&n.file);
                }
                for (_, val) in &n.fields {
                    if let UhdmFieldValue::Str(s) = val {
                        intern(s);
                    }
                }
            }
        }
        let lookup_sym = |s: &str| -> u64 {
            if s.is_empty() {
                0
            } else {
                sym_map.get(s).copied().unwrap_or(0)
            }
        };

        let mut writer = CapnpMessageWriter::new();
        let root = writer.allocate_root(ROOT_DATA_WORDS, ROOT_POINTER_COUNT);
        writer.set_u32(root, 0, self.version);
        writer.set_u32(root, 4, self.nodes.len() as u32);

        // Root slot 0: designs (ObjIndexType list)
        if !self.designs.is_empty() {
            let dlist = writer.allocate_struct_list(
                root.ptr_word(ROOT_DESIGNS_POINTER_SLOT),
                self.designs.len(),
                OBJ_INDEX_DATA_WORDS,
                OBJ_INDEX_POINTER_COUNT,
            );
            for (i, &did) in self.designs.iter().enumerate() {
                let dn = self.node(did);
                let e = dlist.elem(i);
                writer.set_u64(e, OBJ_INDEX_BYTE_OFFSET, dn.factory_index);
                writer.set_u32(e, OBJ_TYPE_BYTE_OFFSET, dn.spec.uhdm_type);
            }
        }

        // Root slot 1: symbols (List(Text))
        writer.allocate_text_list(root.ptr_word(ROOT_SYMBOLS_POINTER_SLOT), &symbols);

        // Each populated concrete factory
        for (&uhdm_type, ids) in &self.factories {
            if ids.is_empty() {
                continue;
            }
            let Some(spec) = schema::try_get_by_uhdm_type(uhdm_type) else {
                continue;
            };
            if spec.root_factory_pointer_slot < 0 {
                continue;
            }
            let slot = spec.root_factory_pointer_slot as usize;
            let list = writer.allocate_struct_list(
                root.ptr_word(slot),
                ids.len(),
                spec.data_words,
                spec.pointer_count,
            );
            let chain_ids = spec.chain_ids;
            for (idx, &nid) in ids.iter().enumerate() {
                let node = self.node(nid);
                let mut cur_struct: StructHandle = list.elem(idx);
                for (ci, &cid) in chain_ids.iter().enumerate() {
                    let Some(cls) = schema::by_class_id(cid) else {
                        break;
                    };
                    for (fi, f) in cls.fields.iter().enumerate() {
                        let Some(val) = node.field_get(cid, fi) else {
                            continue;
                        };
                        match f.kind {
                            UhdmFieldKind::Symbol => {
                                if let UhdmFieldValue::Str(s) = val {
                                    let sid = lookup_sym(s);
                                    writer.set_u64(cur_struct, f.offset, sid);
                                }
                            }
                            UhdmFieldKind::Bool => {
                                if let UhdmFieldValue::Bool(b) = val {
                                    writer.set_bool(cur_struct, f.offset, *b);
                                }
                            }
                            UhdmFieldKind::Int64 => {
                                if let UhdmFieldValue::Int64(v) = val {
                                    writer.set_i64(cur_struct, f.offset, *v);
                                }
                            }
                            UhdmFieldKind::UInt64 => {
                                if let UhdmFieldValue::UInt64(v) = val {
                                    writer.set_u64(cur_struct, f.offset, *v);
                                }
                            }
                            UhdmFieldKind::UInt32 => {
                                if let UhdmFieldValue::UInt32(v) = val {
                                    writer.set_u32(cur_struct, f.offset, *v);
                                }
                            }
                            UhdmFieldKind::UInt16 => {
                                if let UhdmFieldValue::UInt16(v) = val {
                                    writer.set_u16(cur_struct, f.offset, *v);
                                }
                            }
                            UhdmFieldKind::FactoryRef => {
                                if let UhdmFieldValue::Ref(tid) = val {
                                    let tn = self.node(*tid);
                                    writer.set_u64(cur_struct, f.offset, tn.factory_index);
                                }
                            }
                            UhdmFieldKind::ObjRef => {
                                if let UhdmFieldValue::Ref(tid) = val {
                                    let tn = self.node(*tid);
                                    let r = writer.allocate_struct(
                                        cur_struct.ptr_word(f.offset),
                                        OBJ_INDEX_DATA_WORDS,
                                        OBJ_INDEX_POINTER_COUNT,
                                    );
                                    writer.set_u64(r, OBJ_INDEX_BYTE_OFFSET, tn.factory_index);
                                    writer.set_u32(r, OBJ_TYPE_BYTE_OFFSET, tn.spec.uhdm_type);
                                }
                            }
                            UhdmFieldKind::FactoryList => {
                                if let UhdmFieldValue::List(vec) = val {
                                    if !vec.is_empty() {
                                        if vec.len() <= 64 {
                                            let mut buf = [0u64; 64];
                                            for (k, &tid) in vec.iter().enumerate() {
                                                buf[k] = self.node(tid).factory_index;
                                            }
                                            writer.allocate_u64_list(
                                                cur_struct.ptr_word(f.offset),
                                                &buf[..vec.len()],
                                            );
                                        } else {
                                            let indices: Vec<u64> = vec
                                                .iter()
                                                .map(|&tid| self.node(tid).factory_index)
                                                .collect();
                                            writer.allocate_u64_list(
                                                cur_struct.ptr_word(f.offset),
                                                &indices,
                                            );
                                        }
                                    }
                                }
                            }
                            UhdmFieldKind::ObjList => {
                                if let UhdmFieldValue::List(vec) = val {
                                    if !vec.is_empty() {
                                        let ol = writer.allocate_struct_list(
                                            cur_struct.ptr_word(f.offset),
                                            vec.len(),
                                            OBJ_INDEX_DATA_WORDS,
                                            OBJ_INDEX_POINTER_COUNT,
                                        );
                                        for (k, &tid) in vec.iter().enumerate() {
                                            let tn = self.node(tid);
                                            let e = ol.elem(k);
                                            writer.set_u64(
                                                e,
                                                OBJ_INDEX_BYTE_OFFSET,
                                                tn.factory_index,
                                            );
                                            writer.set_u32(
                                                e,
                                                OBJ_TYPE_BYTE_OFFSET,
                                                tn.spec.uhdm_type,
                                            );
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // Pointer slot 0 links to the base struct (or `Any` at the end of the chain)
                    if ci + 1 < chain_ids.len() {
                        if let Some(base_cls) = schema::by_class_id(chain_ids[ci + 1]) {
                            cur_struct = writer.allocate_struct(
                                cur_struct.ptr_word(0),
                                base_cls.data_words,
                                base_cls.pointer_count,
                            );
                        }
                    } else {
                        let any_s = writer.allocate_struct(
                            cur_struct.ptr_word(0),
                            ANY_DATA_WORDS,
                            ANY_POINTER_COUNT,
                        );
                        writer.set_u64(any_s, ANY_UHDM_ID_BYTE_OFFSET, node.uhdm_id);
                        if !node.file.is_empty() {
                            let fid = lookup_sym(&node.file);
                            writer.set_u64(any_s, ANY_VPI_FILE_BYTE_OFFSET, fid);
                        }
                        writer.set_u32(any_s, ANY_VPI_LINE_NO_BYTE_OFFSET, node.line_no);
                        writer.set_u32(any_s, ANY_VPI_END_LINE_NO_BYTE_OFFSET, node.end_line_no);
                        writer.set_u16(any_s, ANY_VPI_COLUMN_NO_BYTE_OFFSET, node.column_no);
                        writer.set_u16(
                            any_s,
                            ANY_VPI_END_COLUMN_NO_BYTE_OFFSET,
                            node.end_column_no,
                        );
                        if let Some(pid) = node.parent {
                            let pn = self.node(pid);
                            let pr = writer.allocate_struct(
                                any_s.ptr_word(ANY_VPI_PARENT_PTR_SLOT),
                                OBJ_INDEX_DATA_WORDS,
                                OBJ_INDEX_POINTER_COUNT,
                            );
                            writer.set_u64(pr, OBJ_INDEX_BYTE_OFFSET, pn.factory_index);
                            writer.set_u32(pr, OBJ_TYPE_BYTE_OFFSET, pn.spec.uhdm_type);
                        }
                    }
                }
            }
        }

        writer.to_packed_bytes()
    }

    pub fn save(&self, path: impl AsRef<Path>) -> Result<(), String> {
        let bytes = self.to_packed_bytes();
        fs::write(path.as_ref(), bytes).map_err(|e| format!("failed to write .uhdm: {e}"))
    }

    /// Loads a packed Cap'n Proto `.uhdm` byte buffer into an in-memory `UhdmDatabase`.
    pub fn from_packed_bytes(packed: &[u8]) -> Result<Self, String> {
        let reader = CapnpMessageReader::from_packed_bytes(packed)?;
        let root = reader
            .root_struct()
            .ok_or_else(|| "missing Cap'n Proto root struct".to_string())?;

        let version = root.read_u32(0);
        if version != 0 && version != FORMAT_VERSION {
            return Err(format!(
                "unsupported UHDM format version {version} (expected {FORMAT_VERSION})"
            ));
        }

        let mut db = Self::new();
        db.version = if version == 0 { FORMAT_VERSION } else { version };

        // Read symbol table
        let mut symbols: Vec<String> = Vec::new();
        if let Some(sym_list) = root.get_list(ROOT_SYMBOLS_POINTER_SLOT) {
            symbols.reserve(sym_list.len());
            for i in 0..sym_list.len() {
                symbols.push(sym_list.get_text(i).unwrap_or_default());
            }
        }
        let get_sym = |id: u64| -> String {
            if id == 0 {
                return String::new();
            }
            match symbols.get(id as usize) {
                Some(s) if s != BAD_SYMBOL && s != "<bad_symbol>" => s.clone(),
                _ => String::new(),
            }
        };

        // Pass 1: allocate nodes for every populated concrete factory
        let mut lookup: HashMap<(u32, u64), UhdmNodeId> = HashMap::new();
        let mut factory_structs: Vec<(UhdmNodeId, &'static UhdmClassSpec, CapnpStruct<'_>)> =
            Vec::new();
        for &cid in schema::CONCRETE_CLASS_IDS {
            let Some(spec) = schema::by_class_id(cid) else {
                continue;
            };
            if spec.root_factory_pointer_slot < 0 {
                continue;
            }
            let Some(list) = root.get_list(spec.root_factory_pointer_slot as usize) else {
                continue;
            };
            let Some(obj_type) = UhdmObjectType::from_u32(spec.uhdm_type) else {
                continue;
            };
            for i in 0..list.len() {
                if let Some(st) = list.get_struct(i) {
                    let nid = db.create(obj_type);
                    let fidx = (i + 1) as u64;
                    lookup.insert((spec.uhdm_type, fidx), nid);
                    factory_structs.push((nid, spec, st));
                }
            }
        }

        // Pass 2: populate all fields and base chain + Any metadata
        for (nid, spec, st) in factory_structs {
            let chain_ids = spec.chain_ids;
            let mut cur_opt = Some(st);
            for (ci, &cid) in chain_ids.iter().enumerate() {
                let Some(cur) = cur_opt else { break };
                let Some(cls) = schema::by_class_id(cid) else {
                    break;
                };
                for (fi, f) in cls.fields.iter().enumerate() {
                    match f.kind {
                        UhdmFieldKind::Symbol => {
                            let sid = cur.read_u64(f.offset);
                            if sid != 0 {
                                let s = get_sym(sid);
                                if !s.is_empty() {
                                    db.node_mut(nid)
                                        .field_set(cid, fi, UhdmFieldValue::Str(s));
                                }
                            }
                        }
                        UhdmFieldKind::Bool => {
                            let b = cur.read_bool(f.offset);
                            if b {
                                db.node_mut(nid)
                                    .field_set(cid, fi, UhdmFieldValue::Bool(true));
                            }
                        }
                        UhdmFieldKind::Int64 => {
                            let v = cur.read_i64(f.offset);
                            if v != 0 {
                                db.node_mut(nid)
                                    .field_set(cid, fi, UhdmFieldValue::Int64(v));
                            }
                        }
                        UhdmFieldKind::UInt64 => {
                            let v = cur.read_u64(f.offset);
                            if v != 0 {
                                db.node_mut(nid)
                                    .field_set(cid, fi, UhdmFieldValue::UInt64(v));
                            }
                        }
                        UhdmFieldKind::UInt32 => {
                            let v = cur.read_u32(f.offset);
                            if v != 0 {
                                db.node_mut(nid)
                                    .field_set(cid, fi, UhdmFieldValue::UInt32(v));
                            }
                        }
                        UhdmFieldKind::UInt16 => {
                            let v = cur.read_u16(f.offset);
                            if v != 0 {
                                db.node_mut(nid)
                                    .field_set(cid, fi, UhdmFieldValue::UInt16(v));
                            }
                        }
                        UhdmFieldKind::FactoryRef => {
                            let fidx = cur.read_u64(f.offset);
                            if fidx != 0 {
                                if let Some(&tid) = lookup.get(&(f.target_uhdm_type, fidx)) {
                                    db.node_mut(nid)
                                        .field_set(cid, fi, UhdmFieldValue::Ref(tid));
                                }
                            }
                        }
                        UhdmFieldKind::ObjRef => {
                            if let Some(r) = cur.get_struct(f.offset) {
                                let fidx = r.read_u64(OBJ_INDEX_BYTE_OFFSET);
                                let otype = r.read_u32(OBJ_TYPE_BYTE_OFFSET);
                                if fidx != 0 {
                                    if let Some(&tid) = lookup.get(&(otype, fidx)) {
                                        db.node_mut(nid)
                                            .field_set(cid, fi, UhdmFieldValue::Ref(tid));
                                    }
                                }
                            }
                        }
                        UhdmFieldKind::FactoryList => {
                            if let Some(fl) = cur.get_list(f.offset) {
                                let mut vec = Vec::with_capacity(fl.len());
                                for k in 0..fl.len() {
                                    let fidx = fl.get_u64(k);
                                    if let Some(&tid) = lookup.get(&(f.target_uhdm_type, fidx)) {
                                        vec.push(tid);
                                    }
                                }
                                if !vec.is_empty() {
                                    db.node_mut(nid)
                                        .field_set(cid, fi, UhdmFieldValue::List(vec));
                                }
                            }
                        }
                        UhdmFieldKind::ObjList => {
                            if let Some(ol) = cur.get_list(f.offset) {
                                let mut vec = Vec::with_capacity(ol.len());
                                for k in 0..ol.len() {
                                    if let Some(r) = ol.get_struct(k) {
                                        let fidx = r.read_u64(OBJ_INDEX_BYTE_OFFSET);
                                        let otype = r.read_u32(OBJ_TYPE_BYTE_OFFSET);
                                        if let Some(&tid) = lookup.get(&(otype, fidx)) {
                                            vec.push(tid);
                                        }
                                    }
                                }
                                if !vec.is_empty() {
                                    db.node_mut(nid)
                                        .field_set(cid, fi, UhdmFieldValue::List(vec));
                                }
                            }
                        }
                    }
                }
                if ci + 1 < chain_ids.len() {
                    cur_opt = cur.get_struct(0);
                } else if let Some(any_s) = cur.get_struct(0) {
                    let uid = any_s.read_u64(ANY_UHDM_ID_BYTE_OFFSET);
                    let fid = any_s.read_u64(ANY_VPI_FILE_BYTE_OFFSET);
                    let lno = any_s.read_u32(ANY_VPI_LINE_NO_BYTE_OFFSET);
                    let elno = any_s.read_u32(ANY_VPI_END_LINE_NO_BYTE_OFFSET);
                    let cno = any_s.read_u16(ANY_VPI_COLUMN_NO_BYTE_OFFSET);
                    let ecno = any_s.read_u16(ANY_VPI_END_COLUMN_NO_BYTE_OFFSET);
                    let parent = any_s.get_struct(ANY_VPI_PARENT_PTR_SLOT).and_then(|pr| {
                        let fidx = pr.read_u64(OBJ_INDEX_BYTE_OFFSET);
                        let otype = pr.read_u32(OBJ_TYPE_BYTE_OFFSET);
                        lookup.get(&(otype, fidx)).copied()
                    });
                    let n = db.node_mut(nid);
                    n.uhdm_id = uid;
                    n.file = get_sym(fid);
                    n.line_no = lno;
                    n.end_line_no = elno;
                    n.column_no = cno;
                    n.end_column_no = ecno;
                    n.parent = parent;
                }
            }
        }

        // Design roots (prefer RootDesignsPointerSlot, fall back to Design factory)
        if let Some(dlist) = root.get_list(ROOT_DESIGNS_POINTER_SLOT) {
            for i in 0..dlist.len() {
                if let Some(r) = dlist.get_struct(i) {
                    let fidx = r.read_u64(OBJ_INDEX_BYTE_OFFSET);
                    let otype = r.read_u32(OBJ_TYPE_BYTE_OFFSET);
                    if let Some(&did) = lookup.get(&(otype, fidx)) {
                        db.designs.push(did);
                    }
                }
            }
        }
        if db.designs.is_empty() {
            if let Some(design_ids) = db.factories.get(&(UhdmObjectType::Design as u32)) {
                db.designs.extend_from_slice(design_ids);
            }
        }

        Ok(db)
    }

    pub fn load(path: impl AsRef<Path>) -> Result<Self, String> {
        let bytes = fs::read(path.as_ref()).map_err(|e| format!("failed to read .uhdm: {e}"))?;
        Self::from_packed_bytes(&bytes)
    }

    pub fn dump_summary(&self) -> String {
        let mut out = String::new();
        out.push_str(&format!(
            "UHDM Database (version={}, nodes={}, designs={})\n",
            self.version,
            self.nodes.len(),
            self.designs.len()
        ));
        for &did in &self.designs {
            let d = self.node(did);
            out.push_str(&format!(
                "  design '{}' (elaborated={})\n",
                d.get_string_field("VpiName").unwrap_or(""),
                d.get_bool_field("VpiElaborated")
            ));
            for &mid in d.get_list_field("TopModules") {
                self.dump_module_rec(mid, 2, &mut out);
            }
        }
        out
    }

    fn dump_module_rec(&self, mid: UhdmNodeId, indent: usize, out: &mut String) {
        let pad = "  ".repeat(indent);
        let m = self.node(mid);
        out.push_str(&format!(
            "{}module_inst '{}' def='{}' full='{}' (ports={}, nets={}, vars={}, assigns={}, processes={}, submods={})\n",
            pad,
            m.get_string_field("VpiName").unwrap_or(""),
            m.get_string_field("VpiDefName").unwrap_or(""),
            m.get_string_field("VpiFullName").unwrap_or(""),
            m.get_list_field("Ports").len(),
            m.get_list_field("Nets").len(),
            m.get_list_field("Variables").len(),
            m.get_list_field("Cont_assigns").len(),
            m.get_list_field("Process").len(),
            m.get_list_field("Modules").len(),
        ));
        for &sub in m.get_list_field("Modules") {
            self.dump_module_rec(sub, indent + 1, out);
        }
    }
}
