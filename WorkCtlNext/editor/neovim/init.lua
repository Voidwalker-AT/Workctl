-- WorkCtl Lightweight Neovim Configuration (R6)
-- Isolated via NVIM_APPNAME=workctl; zero external plugins, zero auto-downloads.
-- Personal Neovim configuration remains completely separate and untouched.

local config_dir = vim.fn.fnamemodify(debug.getinfo(1, "S").source:sub(2), ":p:h")
vim.opt.rtp:prepend(config_dir)

vim.g.mapleader = " "
vim.g.maplocalleader = " "

require("workctl.options")
require("workctl.keymaps")

-- Quiet Graphite monochrome palette with restrained syntax accents
local function apply_quiet_graphite()
  vim.cmd("highlight clear")
  if vim.fn.exists("syntax_on") == 1 then
    vim.cmd("syntax reset")
  end
  vim.o.background = "dark"
  vim.g.colors_name = "workctl-graphite"

  local set = vim.api.nvim_set_hl
  set(0, "Normal",        { fg = "#E8E8E8", bg = "#101112" })
  set(0, "NormalFloat",   { fg = "#E8E8E8", bg = "#18191B" })
  set(0, "FloatBorder",   { fg = "#3A3D42", bg = "#18191B" })
  set(0, "CursorLine",    { bg = "#1A1C1F" })
  set(0, "CursorLineNr",  { fg = "#E8E8E8", bold = true })
  set(0, "LineNr",        { fg = "#656970" })
  set(0, "SignColumn",    { bg = "#101112" })
  set(0, "VertSplit",     { fg = "#2B2D30", bg = "#101112" })
  set(0, "WinSeparator",  { fg = "#2B2D30", bg = "#101112" })
  set(0, "StatusLine",    { fg = "#E8E8E8", bg = "#1D1E20" })
  set(0, "StatusLineNC",  { fg = "#7E828A", bg = "#161719" })
  set(0, "Visual",        { bg = "#2E333B" })
  set(0, "Search",        { fg = "#101112", bg = "#D4D7DD" })
  set(0, "IncSearch",     { fg = "#101112", bg = "#F0F2F5", bold = true })
  set(0, "Pmenu",         { fg = "#D6D8DC", bg = "#1D1E20" })
  set(0, "PmenuSel",      { fg = "#FFFFFF", bg = "#303338" })

  -- Restrained syntax highlights
  set(0, "Comment",       { fg = "#7E828A", italic = true })
  set(0, "String",        { fg = "#A9C5A0" })
  set(0, "Number",        { fg = "#D4B98C" })
  set(0, "Boolean",       { fg = "#D4B98C" })
  set(0, "Keyword",       { fg = "#C8D0DC", bold = true })
  set(0, "Statement",     { fg = "#C8D0DC", bold = true })
  set(0, "Function",      { fg = "#9DBBD8" })
  set(0, "Identifier",    { fg = "#E0E2E6" })
  set(0, "Type",          { fg = "#B8C4D0" })
  set(0, "PreProc",       { fg = "#B5B8BE" })
  set(0, "ErrorMsg",      { fg = "#E07A7A", bold = true })
  set(0, "WarningMsg",    { fg = "#D9B97A" })
end

apply_quiet_graphite()
