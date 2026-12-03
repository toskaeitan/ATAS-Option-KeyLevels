"""Explicit option-family identity. Never infer an index from the numerical size of a level."""
from dataclasses import dataclass


@dataclass(frozen=True)
class Family:
    underlying: str
    units: str
    scale: float

    @property
    def parent(self):
        return [self.underlying + ".OPT"]

    def identity(self):
        return {"underlying": self.underlying, "units": self.units}

    def accepts(self, body):
        if not isinstance(body, dict):
            return False
        # Existing ES archives predate family metadata. NQ has no such legacy.
        if self.underlying == "SPXW" and "underlying" not in body:
            return body.get("units", self.units) == self.units
        return body.get("underlying") == self.underlying and body.get("units") == self.units


FAMILIES = {
    "SPXW": Family("SPXW", "SPX index points", 1.0),
    # Fixed point windows only; no scaling of strikes, GEX scores or the ranking formula.
    "NDXP": Family("NDXP", "NDX index points", 4.0),
}


def get(underlying="SPXW"):
    return FAMILIES[underlying]
