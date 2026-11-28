namespace ScrapBook.Domain.Exceptions;

public sealed class GalleryTimeoutException(Exception innerException) : Exception(null, innerException);
