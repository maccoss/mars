# Test data

## osprey-result.blib, osprey-result-observed.blib

Cut from a real Osprey result library by `dotnet/scripts/make_blib_fixture.py`. See the header
of `BlibLibraryReaderTest.cs`.

## stellar-3scans.raw

A Thermo Stellar run of three ion trap MS2 spectra (ITMS, HCD 30, precursor 413.2496, source
CID 0, 10 and 20 V), 297 KB. Its status log carries the four RF generator temperatures MARS
uses, 16 readings each over 0.5 minutes: RFA1 44.9 C, RFA2 49.8 to 49.1 C, RFC1 37.0 C and
RFC2 31.5 to 31.4 C.

Copied unchanged from ProteoWizard,
`pwiz/data/vendor_readers/Thermo/Reader_Thermo_Test.data/source_cid_test_3scans.raw` at
commit 0e59f73bdffcfa56a8dc294d8fafe876759e60af (added in ProteoWizard/pwiz#3821).
ProteoWizard is licensed under the Apache License, Version 2.0:
https://github.com/ProteoWizard/pwiz/blob/master/LICENSE

Used by `RawTemperatureTest.cs`. Reading it needs a build with pwiz and the vendor licences
accepted, in an x64 process, so those tests do nothing elsewhere.
