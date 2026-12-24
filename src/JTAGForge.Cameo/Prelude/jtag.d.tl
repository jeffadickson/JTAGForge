-- JTAGForge Cameo-JTAG static type declaration prelude (jtag.d.tl)
-- Mirrors the runtime host bindings exposed by JtagHostModule via Cameo HostInterop.

global record JtagErrorInfo
    code: string
    message: string
end

global record DiscoveredTap
    index: integer
    idCode: integer
    idCodeHex: string
    irLength: integer
    matchedEntity: string
end

global record SpiNorReport
    manufacturerId: integer
    memoryType: integer
    capacityCode: integer
    statusRegister: integer
    sfdpValid: boolean
    sfdpMagic: string
    idleMisoHigh: boolean
end

global record SpiNandReport
    manufacturerId: integer
    deviceId: integer
    statusRegister: integer
end

global record OnfiNandReport
    onfiSignature: string
    manufacturerId: integer
    deviceId: integer
    statusRegister: integer
    readyBusyObservedReady: boolean
    busyObserved: boolean
    parameterPageCrcValid: boolean
    computedCrc: integer
    expectedCrc: integer
end

global record I2cScanResult
    foundAddresses: List<integer>
    probedCount: integer
    sclHighIdle: boolean
    sdaHighIdle: boolean
end

global record NetlistSafetySummary
    targetRefDes: string
    lockedPins: List<string>
    lockedNets: List<string>
    forbidden: List<string>
    netCount: integer
end

global record BoardProfile
    boardName: string
    tckHz: number
    ioVoltageV: number
    timeoutMs: number
end

global record SpiNorProgramSummary
    address: integer
    bytesProgrammed: integer
    sectorsErased: integer
    pagesProgrammed: integer
    verified: boolean
end

global record SpiNandProgramSummary
    pageAddress: integer
    columnAddress: integer
    bytesProgrammed: integer
    blockErased: boolean
    verified: boolean
    unlocked: boolean
end

global record BoardChip
    name: string
    kind: string
    sizeBytes: integer
    pageBytes: integer
    address: integer
end

global record ChipReading
    name: string
    hex: string
end

global record ChipCheck
    chip: string
    kind: string
    outcome: string
    detail: string
    readings: List<ChipReading>
end

global record ChipCheckReport
    passed: integer
    failed: integer
    inconclusive: integer
    notTested: integer
    chips: List<ChipCheck>
end

global record MemoryTestSummary
    bytesTested: integer
    addressLinesProven: integer
    originalRestored: boolean
end

global record OnfiNandGeometry
    manufacturer: string
    model: string
    pageBytes: integer
    spareBytes: integer
    pagesPerBlock: integer
    totalBlocks: integer
    eccBitsRequired: integer
end

global record OnfiNandProgramSummary
    page: integer
    column: integer
    bytesProgrammed: integer
    pagesProgrammed: integer
    blocksErased: integer
    otherPagesErased: integer
    verified: boolean
end

global record CameoChipMemory
    check: function(): Result<ChipCheck, JtagErrorInfo>
    read: function(address: integer, length: integer): Result<List<integer>, JtagErrorInfo>
    write: function(address: integer, dataBytes: List<integer> | {integer}): Result<integer, JtagErrorInfo>
    test: function(address?: integer, length?: integer): Result<MemoryTestSummary, JtagErrorInfo>
end

global record CameoParallelBus
    address_bits: function(): integer
    data_bits: function(): integer
    find_line_faults: function(): Result<List<string>, JtagErrorInfo>
    read_words: function(addresses: List<integer> | {integer}): Result<List<integer>, JtagErrorInfo>
    write_words: function(addresses: List<integer> | {integer}, words: List<integer> | {integer}): Result<boolean, JtagErrorInfo>
    memory: function(kind: string): Result<CameoChipMemory, JtagErrorInfo>
end

global record CameoSpiBus
    memory: function(kind: string, sizeBytes: integer, pageBytes?: integer): Result<CameoChipMemory, JtagErrorInfo>
    transfer: function(txBytes: List<integer> | {integer}, rxLength?: integer): Result<List<integer>, JtagErrorInfo>
    sample_idle_miso: function(): Result<boolean, JtagErrorInfo>
    verify_nor: function(expectedMfg?: integer, expectedType?: integer, expectedCap?: integer, requireSfdp?: boolean, expectIdleMisoHigh?: boolean): Result<SpiNorReport, JtagErrorInfo>
    verify_nand: function(expectedMfg?: integer, expectedDev?: integer): Result<SpiNandReport, JtagErrorInfo>
    read_nor: function(address: integer, length: integer): Result<List<integer>, JtagErrorInfo>
    program_nor: function(address: integer, dataBytes: List<integer> | {integer}, eraseSectors?: boolean): Result<SpiNorProgramSummary, JtagErrorInfo>
    read_nand_page: function(pageAddress: integer, columnAddress: integer, length: integer): Result<List<integer>, JtagErrorInfo>
    program_nand_page: function(pageAddress: integer, columnAddress: integer, dataBytes: List<integer> | {integer}, eraseBlock?: boolean, unlock?: boolean, ignoreBadBlocks?: boolean): Result<SpiNandProgramSummary, JtagErrorInfo>
end

global record CameoNand8Bus
    write_bytes: function(dataBytes: List<integer> | {integer}): Result<boolean, JtagErrorInfo>
    deselect: function(): Result<boolean, JtagErrorInfo>
    geometry: function(): Result<OnfiNandGeometry, JtagErrorInfo>
    read: function(page: integer, column: integer, length: integer, includeSpare?: boolean): Result<List<integer>, JtagErrorInfo>
    erase: function(firstBlock: integer, count?: integer, ignoreBadBlocks?: boolean): Result<integer, JtagErrorInfo>
    program: function(page: integer, column: integer, dataBytes: List<integer> | {integer}, eraseBlocks?: boolean, includeSpare?: boolean, ignoreBadBlocks?: boolean): Result<OnfiNandProgramSummary, JtagErrorInfo>
    send_command: function(cmd: integer): Result<boolean, JtagErrorInfo>
    send_address: function(addrBytes: List<integer> | {integer}): Result<boolean, JtagErrorInfo>
    read_bytes: function(count: integer): Result<List<integer>, JtagErrorInfo>
    sample_ready_busy: function(): Result<boolean, JtagErrorInfo>
    verify_onfi: function(expectedMfg?: integer, expectedDev?: integer, requireCrc?: boolean, requireBusyPulse?: boolean): Result<OnfiNandReport, JtagErrorInfo>
end

global record CameoI2cBus
    memory: function(kind: string, address7Bit: integer, sizeBytes: integer, pageBytes?: integer): Result<CameoChipMemory, JtagErrorInfo>
    sample_idle: function(): Result<boolean, JtagErrorInfo>
    probe: function(address7Bit: integer): Result<boolean, JtagErrorInfo>
    write_read: function(address7Bit: integer, writeBytes: List<integer> | {integer}, readCount: integer): Result<List<integer>, JtagErrorInfo>
    scan: function(expectedAddresses?: List<integer> | {integer}): Result<I2cScanResult, JtagErrorInfo>
end

global record CameoGpioBus
    write_pin: function(pin: string, high: boolean): Result<boolean, JtagErrorInfo>
    release_pin: function(pin: string): Result<boolean, JtagErrorInfo>
    read_pin: function(pin: string): Result<boolean, JtagErrorInfo>
    pulse_pin: function(pin: string, activeHigh: boolean, cycles?: integer): Result<List<boolean>, JtagErrorInfo>
end

global record JtagHost
    version: function(): string
    is_pin_allowed: function(pin: string): boolean
    forbid_pin: function(pin: string)
    pin_alias: function(name: string): string
    sleep: function(delayMs: number): Result<boolean, JtagErrorInfo>
    configure_timing: function(tckHz: number, ioVoltageV: number, timeoutMs: number): Result<BoardProfile, JtagErrorInfo>
    check_netlist_safety: function(format: string, source: string, refDes: string): Result<NetlistSafetySummary, JtagErrorInfo>
    scan_chain: function(): Result<List<DiscoveredTap>, JtagErrorInfo>
    sample_pins: function(tapIndex?: integer): Result<Dict<string, boolean>, JtagErrorInfo>
    spi: function(csN: string, sck: string, mosi: string, miso: string, tapIndex?: integer, mode?: integer): Result<CameoSpiBus, JtagErrorInfo>
    nand8: function(ceN: string, cle: string, ale: string, weN: string, reN: string, rbN: string, ioPins: List<string> | {string}, tapIndex?: integer): Result<CameoNand8Bus, JtagErrorInfo>
    i2c: function(scl: string, sda: string, tapIndex?: integer): Result<CameoI2cBus, JtagErrorInfo>
    gpio: function(tapIndex?: integer): Result<CameoGpioBus, JtagErrorInfo>
    parallel: function(ceN: string, oeN: string, weN: string, addressPins: List<string> | {string}, dataPins: List<string> | {string}, tapIndex?: integer): Result<CameoParallelBus, JtagErrorInfo>
    chips: function(): List<BoardChip>
    check_chips: function(chip?: string): Result<ChipCheckReport, JtagErrorInfo>
    chip_spi: function(name: string): Result<CameoSpiBus, JtagErrorInfo>
    chip_nand8: function(name?: string): Result<CameoNand8Bus, JtagErrorInfo>
    chip_i2c: function(name?: string): Result<CameoI2cBus, JtagErrorInfo>
    chip_parallel: function(name: string): Result<CameoParallelBus, JtagErrorInfo>
    require_flash_write: function(): Result<boolean, JtagErrorInfo>
    assert_true: function(name: string, condition: boolean, detail?: string): boolean
    assert_eq: function(name: string, expected: integer, actual: integer, detail?: string): boolean
    assert_bytes_eq: function(name: string, expected: List<integer> | {integer}, actual: List<integer> | {integer}, detail?: string): boolean
end

global jtag: JtagHost
