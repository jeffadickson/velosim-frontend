//! SourceManager: manages source text buffers, include paths, lazy line/column lookups,
//! `line directives, and macro expansion buffers.

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};

use crate::text::source_location::{BufferID, SourceLocation, SourceRange};

/// A source text buffer assigned to the SourceManager.
#[derive(Debug, Clone)]
pub struct SourceBuffer {
    pub data: Arc<str>,
    pub id: BufferID,
}

#[derive(Debug, Clone)]
struct LineDirectiveInfo {
    line_in_file: usize,
    line_of_directive: usize,
    name: String,
    #[allow(dead_code)]
    level: u8,
}

#[derive(Debug, Clone)]
struct FileData {
    name: String,
    directory: Option<PathBuf>,
    data: Arc<str>,
    line_offsets: OnceLock<Vec<usize>>,
    line_directives: Vec<LineDirectiveInfo>,
}

impl FileData {
    #[inline]
    fn line_offsets(&self) -> &[usize] {
        self.line_offsets
            .get_or_init(|| compute_line_offsets(&self.data))
    }
}

#[derive(Debug, Clone)]
struct FileInfo {
    data: FileData,
    include_loc: SourceLocation,
}

#[derive(Debug, Clone)]
struct ExpansionInfo {
    original_loc: SourceLocation,
    expansion_range: SourceRange,
    macro_name: String,
    is_from_arg: bool,
}

#[derive(Debug, Clone)]
enum BufferEntry {
    Invalid,
    File(FileInfo),
    Expansion(ExpansionInfo),
}

/// Manages source buffers, include resolution, lazy line/column calculations, and expansion locations.
#[derive(Debug, Clone)]
pub struct SourceManager {
    buffers: Vec<BufferEntry>,
    include_dirs: Vec<PathBuf>,
    system_include_dirs: Vec<PathBuf>,
    file_cache: HashMap<PathBuf, Arc<str>>,
    has_macros: bool,
    has_includes: bool,
    total_source_len: usize,
}

impl Default for SourceManager {
    fn default() -> Self {
        Self::new()
    }
}

impl SourceManager {
    pub fn new() -> Self {
        Self {
            buffers: vec![BufferEntry::Invalid], // BufferID(0) is invalid
            include_dirs: Vec::new(),
            system_include_dirs: Vec::new(),
            file_cache: HashMap::new(),
            has_macros: false,
            has_includes: false,
            total_source_len: 0,
        }
    }

    #[inline]
    pub fn has_macros(&self) -> bool {
        self.has_macros
    }

    #[inline]
    pub fn has_includes(&self) -> bool {
        self.has_includes
    }

    #[inline]
    pub fn has_expansions(&self) -> bool {
        self.has_macros || self.has_includes
    }

    #[inline]
    pub fn total_source_len(&self) -> usize {
        self.total_source_len
    }

    /// Canonical paths of every source file and transitively included header read so far.
    pub fn loaded_file_paths(&self) -> Vec<PathBuf> {
        self.file_cache.keys().cloned().collect()
    }

    pub fn add_user_directories(&mut self, path: impl AsRef<Path>) {
        self.include_dirs.push(path.as_ref().to_path_buf());
    }

    pub fn add_system_directories(&mut self, path: impl AsRef<Path>) {
        self.system_include_dirs.push(path.as_ref().to_path_buf());
    }

    pub fn assign_text(&mut self, text: impl Into<String>) -> SourceBuffer {
        self.assign_text_with_name("<source>", text)
    }

    pub fn assign_text_with_name(
        &mut self,
        name: impl Into<String>,
        text: impl Into<String>,
    ) -> SourceBuffer {
        self.assign_buffer_internal(
            name.into(),
            None,
            Arc::from(text.into()),
            SourceLocation::NO_LOCATION,
        )
    }

    pub fn read_source(&mut self, path: impl AsRef<Path>) -> Result<SourceBuffer, std::io::Error> {
        let p = path.as_ref();
        let canon = fs::canonicalize(p).unwrap_or_else(|_| p.to_path_buf());
        let data = if let Some(cached) = self.file_cache.get(&canon) {
            Arc::clone(cached)
        } else {
            let content = fs::read_to_string(p)?;
            let arc: Arc<str> = Arc::from(content);
            self.file_cache.insert(canon.clone(), Arc::clone(&arc));
            arc
        };
        let dir = p.parent().map(|d| d.to_path_buf());
        Ok(self.assign_buffer_internal(
            p.to_string_lossy().into_owned(),
            dir,
            data,
            SourceLocation::NO_LOCATION,
        ))
    }

    pub fn read_header(
        &mut self,
        path: &str,
        included_from: SourceLocation,
        is_system_path: bool,
    ) -> Result<SourceBuffer, std::io::Error> {
        let candidate = Path::new(path);
        let resolved = if candidate.is_absolute() && candidate.exists() {
            Some(candidate.to_path_buf())
        } else {
            let mut found = None;
            if !is_system_path {
                let orig = self.get_fully_original_loc(included_from);
                if let Some(BufferEntry::File(fi)) = self.buffers.get(orig.buffer().id() as usize) {
                    if let Some(dir) = &fi.data.directory {
                        let p = dir.join(candidate);
                        if p.exists() {
                            found = Some(p);
                        }
                    }
                }
                if found.is_none() {
                    for dir in &self.include_dirs {
                        let p = dir.join(candidate);
                        if p.exists() {
                            found = Some(p);
                            break;
                        }
                    }
                }
            }
            if found.is_none() {
                for dir in &self.system_include_dirs {
                    let p = dir.join(candidate);
                    if p.exists() {
                        found = Some(p);
                        break;
                    }
                }
            }
            if found.is_none() && candidate.exists() {
                found = Some(candidate.to_path_buf());
            }
            found
        };

        let path_buf = resolved.ok_or_else(|| {
            std::io::Error::new(
                std::io::ErrorKind::NotFound,
                format!("could not find include file '{}'", path),
            )
        })?;

        let canon = fs::canonicalize(&path_buf).unwrap_or_else(|_| path_buf.clone());
        let data = if let Some(cached) = self.file_cache.get(&canon) {
            Arc::clone(cached)
        } else {
            let content = fs::read_to_string(&path_buf)?;
            let arc: Arc<str> = Arc::from(content);
            self.file_cache.insert(canon, Arc::clone(&arc));
            arc
        };

        let dir = path_buf.parent().map(|d| d.to_path_buf());
        Ok(self.assign_buffer_internal(
            path_buf.to_string_lossy().into_owned(),
            dir,
            data,
            included_from,
        ))
    }

    fn assign_buffer_internal(
        &mut self,
        name: String,
        directory: Option<PathBuf>,
        data: Arc<str>,
        include_loc: SourceLocation,
    ) -> SourceBuffer {
        if include_loc.valid() {
            self.has_includes = true;
        }
        self.total_source_len += data.len();
        let id = BufferID::new(self.buffers.len() as u32);
        self.buffers.push(BufferEntry::File(FileInfo {
            data: FileData {
                name,
                directory,
                data: Arc::clone(&data),
                line_offsets: OnceLock::new(),
                line_directives: Vec::new(),
            },
            include_loc,
        }));
        SourceBuffer { data, id }
    }

    pub fn create_expansion_source(
        &mut self,
        original_loc: SourceLocation,
        expansion_range: SourceRange,
        macro_name: impl Into<String>,
        is_from_arg: bool,
    ) -> BufferID {
        self.has_macros = true;
        let id = BufferID::new(self.buffers.len() as u32);
        self.buffers.push(BufferEntry::Expansion(ExpansionInfo {
            original_loc,
            expansion_range,
            macro_name: macro_name.into(),
            is_from_arg,
        }));
        id
    }

    pub fn add_line_directive(
        &mut self,
        loc: SourceLocation,
        line_num: usize,
        name: String,
        level: u8,
    ) {
        let actual_line = self.get_raw_line_number(loc);
        if let Some(BufferEntry::File(fi)) = self.buffers.get_mut(loc.buffer().id() as usize) {
            fi.data.line_directives.push(LineDirectiveInfo {
                line_in_file: actual_line,
                line_of_directive: line_num,
                name,
                level,
            });
        }
    }

    pub fn get_source_text(&self, buffer: BufferID) -> Option<&str> {
        match self.buffers.get(buffer.id() as usize) {
            Some(BufferEntry::File(fi)) => Some(&fi.data.data),
            _ => None,
        }
    }

    pub fn get_raw_file_name(&self, buffer: BufferID) -> &str {
        match self.buffers.get(buffer.id() as usize) {
            Some(BufferEntry::File(fi)) => &fi.data.name,
            _ => "",
        }
    }

    pub fn get_file_name(&self, loc: SourceLocation) -> &str {
        let orig = self.get_fully_expanded_loc(loc);
        if let Some(BufferEntry::File(fi)) = self.buffers.get(orig.buffer().id() as usize) {
            if !fi.data.line_directives.is_empty() {
                let raw_line = compute_line_number(fi.data.line_offsets(), orig.offset());
                if let Some(dir) = fi
                    .data
                    .line_directives
                    .iter()
                    .rev()
                    .find(|d| d.line_in_file < raw_line)
                {
                    return &dir.name;
                }
            }
            return &fi.data.name;
        }
        ""
    }

    pub fn get_raw_line_number(&self, loc: SourceLocation) -> usize {
        if let Some(BufferEntry::File(fi)) = self.buffers.get(loc.buffer().id() as usize) {
            return compute_line_number(fi.data.line_offsets(), loc.offset());
        }
        0
    }

    pub fn get_line_number(&self, loc: SourceLocation) -> usize {
        let orig = self.get_fully_expanded_loc(loc);
        if let Some(BufferEntry::File(fi)) = self.buffers.get(orig.buffer().id() as usize) {
            let raw_line = compute_line_number(fi.data.line_offsets(), orig.offset());
            if !fi.data.line_directives.is_empty() {
                if let Some(dir) = fi
                    .data
                    .line_directives
                    .iter()
                    .rev()
                    .find(|d| d.line_in_file < raw_line)
                {
                    return dir.line_of_directive + (raw_line - dir.line_in_file - 1);
                }
            }
            return raw_line;
        }
        0
    }

    pub fn get_column_number(&self, loc: SourceLocation) -> usize {
        let orig = self.get_fully_expanded_loc(loc);
        if let Some(BufferEntry::File(fi)) = self.buffers.get(orig.buffer().id() as usize) {
            let offsets = fi.data.line_offsets();
            let line = compute_line_number(offsets, orig.offset());
            if line > 0 && line <= offsets.len() {
                let line_start = offsets[line - 1];
                return orig.offset().saturating_sub(line_start) + 1;
            }
        }
        0
    }

    pub fn get_line_text(&self, loc: SourceLocation) -> Option<&str> {
        let orig = self.get_fully_expanded_loc(loc);
        if let Some(BufferEntry::File(fi)) = self.buffers.get(orig.buffer().id() as usize) {
            let offsets = fi.data.line_offsets();
            let line = compute_line_number(offsets, orig.offset());
            if line > 0 && line <= offsets.len() {
                let start = offsets[line - 1];
                let end = if line < offsets.len() {
                    offsets[line]
                } else {
                    fi.data.data.len()
                };
                let slice = &fi.data.data[start..end];
                return Some(slice.trim_end_matches(['\r', '\n']));
            }
        }
        None
    }

    #[inline]
    pub fn is_file_loc(&self, loc: SourceLocation) -> bool {
        matches!(self.buffers.get(loc.buffer().id() as usize), Some(BufferEntry::File(_)))
    }

    #[inline]
    pub fn is_macro_loc(&self, loc: SourceLocation) -> bool {
        self.has_macros
            && matches!(
                self.buffers.get(loc.buffer().id() as usize),
                Some(BufferEntry::Expansion(_))
            )
    }

    #[inline]
    pub fn is_macro_arg_loc(&self, loc: SourceLocation) -> bool {
        self.has_macros
            && matches!(
                self.buffers.get(loc.buffer().id() as usize),
                Some(BufferEntry::Expansion(e)) if e.is_from_arg
            )
    }

    #[inline]
    pub fn is_included_file_loc(&self, loc: SourceLocation) -> bool {
        self.has_includes
            && matches!(
                self.buffers.get(loc.buffer().id() as usize),
                Some(BufferEntry::File(fi)) if fi.include_loc.valid()
            )
    }

    /// Returns true if the location came from a macro expansion or an included file.
    #[inline]
    pub fn is_preprocessed_loc(&self, loc: SourceLocation) -> bool {
        (self.has_macros || self.has_includes)
            && (self.is_macro_loc(loc) || self.is_included_file_loc(loc))
    }

    pub fn get_included_from(&self, buffer: BufferID) -> SourceLocation {
        match self.buffers.get(buffer.id() as usize) {
            Some(BufferEntry::File(fi)) => fi.include_loc,
            _ => SourceLocation::NO_LOCATION,
        }
    }

    pub fn get_macro_name(&self, loc: SourceLocation) -> &str {
        match self.buffers.get(loc.buffer().id() as usize) {
            Some(BufferEntry::Expansion(e)) => &e.macro_name,
            _ => "",
        }
    }

    pub fn get_original_loc(&self, loc: SourceLocation) -> SourceLocation {
        match self.buffers.get(loc.buffer().id() as usize) {
            Some(BufferEntry::Expansion(e)) => e.original_loc.add(loc.offset()),
            _ => loc,
        }
    }

    pub fn get_expansion_loc(&self, loc: SourceLocation) -> SourceLocation {
        match self.buffers.get(loc.buffer().id() as usize) {
            Some(BufferEntry::Expansion(e)) => e.expansion_range.start,
            _ => loc,
        }
    }

    pub fn get_expansion_range(&self, buffer: BufferID) -> SourceRange {
        match self.buffers.get(buffer.id() as usize) {
            Some(BufferEntry::Expansion(e)) => e.expansion_range,
            _ => SourceRange::NO_LOCATION,
        }
    }

    pub fn get_fully_original_loc(&self, mut loc: SourceLocation) -> SourceLocation {
        if !self.has_macros {
            return loc;
        }
        while self.is_macro_loc(loc) {
            loc = self.get_original_loc(loc);
        }
        loc
    }

    pub fn get_fully_expanded_loc(&self, mut loc: SourceLocation) -> SourceLocation {
        if !self.has_macros {
            return loc;
        }
        while self.is_macro_loc(loc) {
            loc = self.get_expansion_loc(loc);
        }
        loc
    }
}

fn compute_line_offsets(text: &str) -> Vec<usize> {
    let mut offsets = Vec::with_capacity((text.len() / 32).max(64));
    offsets.push(0);
    let bytes = text.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'\n' => {
                offsets.push(i + 1);
                i += 1;
            }
            b'\r' => {
                if i + 1 < bytes.len() && bytes[i + 1] == b'\n' {
                    i += 2;
                } else {
                    i += 1;
                }
                offsets.push(i);
            }
            _ => i += 1,
        }
    }
    offsets
}

fn compute_line_number(offsets: &[usize], offset: usize) -> usize {
    match offsets.binary_search(&offset) {
        Ok(idx) => idx + 1,
        Err(idx) => idx,
    }
}
