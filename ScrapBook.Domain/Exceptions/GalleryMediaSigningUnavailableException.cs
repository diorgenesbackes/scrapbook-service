namespace ScrapBook.Domain.Exceptions;

public sealed class GalleryMediaSigningUnavailableException(Exception? innerException = null) : Exception(null, innerException);
